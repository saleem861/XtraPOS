import { Camera, CloudUpload, Images, Play, RotateCcw, Video, X } from "lucide-react";
import { useEffect, useRef, useState, type ChangeEvent } from "react";
import type { TaskField, TaskFileInfo } from "../api/dailyTasks";
import { isPhoneUi } from "../centralHost/mobile";
import type { PendingFile } from "../dailyTasks/taskOutbox";
import { base64Of, dataUrl, MAX_VIDEO_BYTES, photoFromFile, photoOf, thumbOf, VIDEO_BITS, VIDEO_SECONDS, videoType, type Captured } from "../dailyTasks/taskMedia";
import { Dialog } from "./AttendanceDialogs";
import { Waiting } from "./Waiting";

/** من أين تأتي ملفات هذه المهمة وإلى أين تذهب. بدونه (المعاينة) الأزرار للعرض فقط. */
export interface MediaPort {
  files: TaskFileInfo[];
  pending: PendingFile[];
  load: (id: string, thumb: boolean) => Promise<Blob>;
  /** يعيد معرّف الملف بعد حفظه على الجهاز. */
  add: (field: TaskField, captured: Captured) => Promise<string>;
}

/** رابط مؤقت لملف خاص: يُحمَّل بصلاحية المستخدم ولا رابط عام له. */
function useFile(load: MediaPort["load"], id: string | null, thumb: boolean): { url: string | null; error: string } {
  const [state, setState] = useState<{ url: string | null; error: string }>({ url: null, error: "" });
  const loader = useRef(load);
  loader.current = load;
  useEffect(() => {
    if (!id) return;
    let url: string | null = null;
    let active = true;
    setState({ url: null, error: "" });
    loader.current(id, thumb).then((blob) => {
      if (!active) return;
      url = URL.createObjectURL(blob);
      setState({ url, error: "" });
    }, (failure) => { if (active) setState({ url: null, error: failure instanceof Error ? failure.message : "تعذر فتح الملف." }); });
    return () => { active = false; if (url) URL.revokeObjectURL(url); };
  }, [id, thumb]);
  return state;
}

function Viewer({ title, video, url, error, onClose }: { title: string; video: boolean; url: string | null; error: string; onClose: () => void }) {
  return (
    <Dialog title={title} onCancel={onClose}>
      <div className="daily-dialog daily-viewer">
        {error ? <p className="form-error" role="alert">{error}</p> : !url ? <Waiting label="جاري التحميل…" compact /> : video ? <video src={url} controls playsInline /> : <img src={url} alt={title} />}
        <div className="attendance-dialog-actions"><button type="button" className="primary-button" onClick={onClose}>إغلاق</button></div>
      </div>
    </Dialog>
  );
}

/** صورة مصغرة تُفتح بالضغط. الأصل يُحمَّل عند الفتح فقط. */
export function TaskFileThumb({ file, label, load, onRemove }: { file: TaskFileInfo; label: string; load: MediaPort["load"]; onRemove?: () => void }) {
  const [open, setOpen] = useState(false);
  const thumb = useFile(load, file.kept ? file.id : null, true);
  const full = useFile(load, open ? file.id : null, false);
  return (
    <span className="daily-thumb">
      <button type="button" disabled={!file.kept} aria-label={`فتح ${label}`} onClick={() => setOpen(true)}>
        {thumb.url ? <img src={thumb.url} alt="" /> : file.video ? <Video aria-hidden="true" /> : <Camera aria-hidden="true" />}
        {file.video ? <Play className="daily-thumb-play" aria-hidden="true" /> : null}
      </button>
      {!file.kept ? <small>انتهت مدة الحفظ</small> : file.repeated ? <small className="is-repeated">الملف نفسه في مهمة أخرى</small> : null}
      {onRemove ? <button type="button" className="daily-thumb-remove" aria-label={`إزالة ${label}`} onClick={onRemove}><X aria-hidden="true" /></button> : null}
      {open ? <Viewer title={label} video={file.video} url={full.url} error={full.error} onClose={() => setOpen(false)} /> : null}
    </span>
  );
}

function PendingThumb({ file, label, onRemove }: { file: PendingFile; label: string; onRemove?: () => void }) {
  const [open, setOpen] = useState(false);
  return (
    <span className="daily-thumb is-waiting">
      <button type="button" aria-label={`فتح ${label}`} onClick={() => setOpen(true)}>{file.thumb ? <img src={dataUrl("image/jpeg", file.thumb)} alt="" /> : <Video aria-hidden="true" />}</button>
      <small><CloudUpload aria-hidden="true" />لم تُرفع بعد</small>
      {onRemove ? <button type="button" className="daily-thumb-remove" aria-label={`إزالة ${label}`} onClick={onRemove}><X aria-hidden="true" /></button> : null}
      {open ? <Viewer title={label} video={file.video} url={dataUrl(file.type, file.data)} error="" onClose={() => setOpen(false)} /> : null}
    </span>
  );
}

/** حقل صورة أو فيديو. لا تُفتح الكاميرا إلا بضغطة. */
export function TaskMediaField({ field, ids, media, disabled, onChange }: { field: TaskField; ids: string[]; media?: MediaPort; disabled?: boolean; onChange: (ids: string[]) => void }) {
  const video = field.kind === "video";
  const [camera, setCamera] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const input = useRef<HTMLInputElement>(null);
  const picker = useRef<HTMLInputElement>(null);
  // إضافة صورتين متتاليتين: الثانية تُبنى على الأولى لا على ما عُرض عند بدئها.
  const current = useRef(ids);
  current.current = ids;
  const max = field.max ?? 1;
  const full = ids.length >= max;

  async function add(make: () => Promise<Captured>) {
    setBusy(true);
    setError("");
    try {
      const id = await media!.add(field, await make());
      const next = [...current.current, id];
      current.current = next;
      onChange(next);
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : "تعذر حفظ الملف.");
    } finally {
      setBusy(false);
    }
  }
  // كاميرا الهاتف نفسها أوضح للصور. الحاسوب والفيديو من داخل البرنامج.
  const native = !video && isPhoneUi();
  // «السماح بالمعرض» يضيف المعرض إلى التصوير ولا يأخذ مكانه.
  const gallery = !video && !!field.gallery;
  const take = (event: ChangeEvent<HTMLInputElement>) => { const file = event.target.files?.[0]; event.target.value = ""; if (file) void add(() => photoFromFile(file)); };
  return (
    <div className="daily-media">
      {ids.length ? (
        <div className="daily-thumbs">
          {ids.map((id, index) => {
            const label = `${field.label} ${index + 1}`;
            const remove = disabled ? undefined : () => onChange(ids.filter((entry) => entry !== id));
            const waiting = media?.pending.find((file) => file.key === id);
            if (waiting) return <PendingThumb key={id} file={waiting} label={label} onRemove={remove} />;
            const file = media?.files.find((entry) => entry.id === id) ?? { id, field: field.key, video, repeated: false, takenAt: null, at: "", by: "", kept: true };
            return media ? <TaskFileThumb key={id} file={file} label={label} load={media.load} onRemove={remove} /> : null;
          })}
        </div>
      ) : null}
      {full && !disabled ? null : (
        <div className="daily-capture-row">
          <button type="button" className="ghost-button daily-capture" disabled={disabled || busy || !media} onClick={() => (native ? input.current?.click() : setCamera(true))}>
            {video ? <Video aria-hidden="true" /> : <Camera aria-hidden="true" />}{busy ? "جاري الحفظ…" : video ? `تصوير فيديو (حتى ${VIDEO_SECONDS} ثانية)` : ids.length ? "صورة أخرى" : "التقاط صورة"}
          </button>
          {gallery ? <button type="button" className="ghost-button daily-capture" disabled={disabled || busy || !media} onClick={() => picker.current?.click()}><Images aria-hidden="true" />من المعرض</button> : null}
        </div>
      )}
      {(field.min ?? 1) > 1 || max > 1 ? <small>{`المضاف ${ids.length}، المطلوب ${(field.min ?? 1) === max ? max : `من ${field.min ?? 1} إلى ${max}`}`}</small> : null}
      {native ? <input ref={input} type="file" accept="image/*" hidden aria-label={field.label} capture="environment" onChange={take} /> : null}
      {gallery ? <input ref={picker} type="file" accept="image/*" hidden aria-label={`${field.label} من المعرض`} onChange={take} /> : null}
      {error ? <p className="form-error" role="alert">{error}</p> : null}
      {camera ? <CameraDialog video={video} title={field.label} onCancel={() => setCamera(false)} onDone={(captured) => { setCamera(false); void add(async () => captured); }} /> : null}
    </div>
  );
}

/** الكاميرا داخل البرنامج: معاينة، ثم التقاط، ثم «استعمال» أو «إعادة». بلا ميكروفون. */
function CameraDialog({ video, title, onCancel, onDone }: { video: boolean; title: string; onCancel: () => void; onDone: (captured: Captured) => void }) {
  const view = useRef<HTMLVideoElement>(null);
  const stream = useRef<MediaStream | null>(null);
  const recorder = useRef<MediaRecorder | null>(null);
  const [ready, setReady] = useState(false);
  const [error, setError] = useState("");
  const [left, setLeft] = useState<number | null>(null);
  const [shot, setShot] = useState<Captured | null>(null);
  const type = video ? videoType() : null;

  useEffect(() => {
    let active = true;
    if (video && !type) { setError("هذا الجهاز لا يدعم تصوير الفيديو من البرنامج."); return; }
    const opening = navigator.mediaDevices?.getUserMedia?.({ video: { facingMode: { ideal: "environment" }, width: { ideal: video ? 854 : 1920 }, height: { ideal: video ? 480 : 1080 } }, audio: false }) ?? Promise.reject(new Error("no camera"));
    opening.then((opened) => {
      if (!active) { opened.getTracks().forEach((track) => track.stop()); return; }
      stream.current = opened;
      if (view.current) view.current.srcObject = opened;
      setReady(true);
    }, () => { if (active) setError("تعذر فتح الكاميرا. اسمح باستعمالها من إعدادات المتصفح ثم أعد المحاولة."); });
    return () => {
      active = false;
      if (recorder.current?.state === "recording") recorder.current.stop();
      stream.current?.getTracks().forEach((track) => track.stop());
    };
  }, [video, type]);

  useEffect(() => {
    if (left === null) return;
    if (left <= 0) { if (recorder.current?.state === "recording") recorder.current.stop(); return; }
    const timer = window.setTimeout(() => setLeft(left - 1), 1000);
    return () => window.clearTimeout(timer);
  }, [left]);

  function take() {
    const element = view.current;
    if (!element?.videoWidth) return;
    setShot(photoOf(element, element.videoWidth, element.videoHeight));
  }
  function record() {
    if (!stream.current || !type) return;
    const parts: Blob[] = [];
    const thumb = view.current ? thumbOf(view.current) : null;
    const next = new MediaRecorder(stream.current, { mimeType: type, videoBitsPerSecond: VIDEO_BITS });
    next.ondataavailable = (event) => { if (event.data.size) parts.push(event.data); };
    next.onstop = () => {
      setLeft(null);
      const blob = new Blob(parts, { type });
      if (blob.size > MAX_VIDEO_BYTES) { setError("المقطع كبير. صوّر مقطعاً أقصر."); return; }
      base64Of(blob).then((data) => setShot({ data, type, thumb, video: true }), (failure) => setError((failure as Error).message));
    };
    recorder.current = next;
    setError("");
    next.start();
    setLeft(VIDEO_SECONDS);
  }

  return (
    <Dialog title={title} onCancel={onCancel}>
      <div className="daily-dialog daily-viewer">
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <video ref={view} autoPlay muted playsInline hidden={!!shot} />
        {shot ? shot.video ? <video src={dataUrl(shot.type, shot.data)} controls playsInline /> : <img src={dataUrl(shot.type, shot.data)} alt="معاينة الصورة" /> : null}
        {left !== null ? <p className="daily-recording" role="status">يسجل الآن، بقي {left} ثانية</p> : null}
        <div className="attendance-dialog-actions">
          {shot ? <>
            <button type="button" className="primary-button" onClick={() => onDone(shot)}>{shot.video ? "استعمال الفيديو" : "استعمال الصورة"}</button>
            <button type="button" className="ghost-button" onClick={() => setShot(null)}><RotateCcw aria-hidden="true" />إعادة التصوير</button>
          </> : left !== null ? <button type="button" className="primary-button is-danger" onClick={() => recorder.current?.stop()}>إيقاف التسجيل</button>
            : <button type="button" className="primary-button" disabled={!ready} onClick={() => (video ? record() : take())}>{video ? "بدء التسجيل" : "التقاط"}</button>}
          <button type="button" className="ghost-button" onClick={onCancel}>إلغاء</button>
        </div>
      </div>
    </Dialog>
  );
}
