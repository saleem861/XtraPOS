import { Camera, CircleCheck, QrCode } from "lucide-react";
import { useEffect, useRef, useState } from "react";
import type { MyAttendance, PunchProof } from "../api/attendance";
import { fileText, photoText, photoUrl, proofSteps } from "../attendance/punchProof";
import { scanAvailable } from "../scan/codeScanner";
import { Dialog, useSaving } from "./AttendanceDialogs";
import { CodeScannerOverlay } from "./ScanButton";
import "./attendance.css";

const digits = (value: string) => value.replace(/\D/g, "").slice(0, 8);
const BRANCH_CODE = "XTA1.";

/** ما فعّلته الإدارة من التحقق، في نافذة واحدة بعد السحب وقبل البصمة. لا تظهر افتراضياً. */
export function AttendanceProofDialog({ mine, action, onCancel, onSubmit }: {
  mine: MyAttendance;
  action: "in" | "out";
  onCancel: () => void;
  onSubmit: (proof: PunchProof) => Promise<void>;
}) {
  const steps = proofSteps(mine, action);
  const branches = mine.branches ?? [];
  const [branchId, setBranchId] = useState(branches.length === 1 ? branches[0].id : "");
  const [pin, setPin] = useState("");
  const [photo, setPhoto] = useState("");
  const [code, setCode] = useState("");
  // الرمز وحده: تُفتح الكاميرا مباشرة بلا خطوة زائدة.
  const [scanning, setScanning] = useState(steps[0] === "qr" && scanAvailable());
  const { saving, error, setError, run } = useSaving();
  const complete = steps.every((step) => ({ branch: branchId, pin: pin.length >= 4, photo, qr: code })[step]);

  function scanned(text: string) {
    setScanning(false);
    if (text.trim().startsWith(BRANCH_CODE)) { setCode(text.trim()); setError(""); }
    else setError("هذا ليس رمز الدوام. امسح الرمز المعروض على شاشة الفرع.");
  }

  return (
    <Dialog title={action === "in" ? "تسجيل الحضور" : "تسجيل الانصراف"} onCancel={onCancel}>
      <form onSubmit={(event) => {
        event.preventDefault();
        if (!complete) return;
        void run(async () => {
          try {
            await onSubmit({
              ...(steps.includes("branch") ? { branchId } : {}),
              ...(steps.includes("pin") ? (mine.hasPin ? { pin } : { newPin: pin }) : {}),
              ...(steps.includes("photo") ? { photo } : {}),
              ...(steps.includes("qr") ? { qr: code } : {}),
            });
          } catch (failure) {
            // الرمز المتغير انتهى أو لم يُقبل: يُمسح من جديد.
            setCode("");
            throw failure;
          }
        });
      }}>
        <div className="attendance-fields">
          {steps.includes("branch") ? (
            <label className="is-wide">الفرع الذي تعمل فيه الآن
              <select value={branchId} onChange={(event) => setBranchId(event.target.value)}>
                <option value="">اختر الفرع</option>
                {branches.map((branch) => <option key={branch.id} value={branch.id}>{branch.name}</option>)}
              </select>
            </label>
          ) : null}
          {steps.includes("pin") ? (
            <label className="is-wide">{mine.hasPin ? "رمز الدوام" : "اختر رمز دوام خاصاً بك (4 إلى 8 أرقام)"}
              <input type="password" inputMode="numeric" autoComplete="off" value={pin} onChange={(event) => setPin(digits(event.target.value))} />
            </label>
          ) : null}
        </div>
        {steps.includes("photo") ? <Selfie photo={photo} onPhoto={setPhoto} onError={setError} /> : null}
        {steps.includes("qr") ? (
          scanAvailable() ? (
            <button type="button" className="attendance-proof-button" data-done={!!code} onClick={() => setScanning(true)}>
              {code ? <CircleCheck aria-hidden="true" /> : <QrCode aria-hidden="true" />}{code ? "تم مسح رمز الفرع" : "امسح رمز الفرع"}
            </button>
          ) : <p className="attendance-hint">رمز الفرع يُمسح بكاميرا الهاتف. سجّل دوامك من هاتفك.</p>
        ) : null}
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <div className="attendance-dialog-actions">
          <button type="submit" className="primary-button" disabled={saving || !complete}>{saving ? "جاري التسجيل…" : "تأكيد"}</button>
          <button type="button" className="ghost-button" onClick={onCancel}>رجوع</button>
        </div>
      </form>
      {scanning ? <CodeScannerOverlay onScan={scanned} onClose={() => setScanning(false)} /> : null}
    </Dialog>
  );
}

/** الكاميرا الأمامية مباشرة. جهاز لا يسمح بها: التقاط من تطبيق الكاميرا. */
function Selfie({ photo, onPhoto, onError }: { photo: string; onPhoto: (photo: string) => void; onError: (text: string) => void }) {
  const video = useRef<HTMLVideoElement>(null);
  const [state, setState] = useState<"starting" | "live" | "none">("starting");

  useEffect(() => {
    if (photo) return;
    let stream: MediaStream | null = null;
    let active = true;
    setState("starting");
    const camera = navigator.mediaDevices?.getUserMedia?.({ video: { facingMode: "user", width: { ideal: 960 } }, audio: false }) ?? Promise.reject(new Error("no camera"));
    camera.then(
      (next) => {
        if (!active || !video.current) { next.getTracks().forEach((track) => track.stop()); return; }
        stream = next;
        video.current.srcObject = next;
        void video.current.play().catch(() => undefined);
        setState("live");
      },
      () => { if (active) setState("none"); },
    );
    return () => { active = false; stream?.getTracks().forEach((track) => track.stop()); };
  }, [photo]);

  async function capture(source: () => Promise<string>) {
    try { onPhoto(await source()); } catch (failure) { onError(failure instanceof Error ? failure.message : "تعذر تجهيز الصورة."); }
  }

  if (photo) {
    return (
      <div className="attendance-selfie">
        <img src={photoUrl(photo)} alt="صورتك" />
        <button type="button" className="ghost-button" onClick={() => onPhoto("")}>إعادة التصوير</button>
      </div>
    );
  }
  return (
    <div className="attendance-selfie">
      {state === "none" ? (
        <label className="attendance-proof-button"><Camera aria-hidden="true" />التقط صورتك
          <input type="file" accept="image/*" capture="user" onChange={(event) => { const file = event.target.files?.[0]; if (file) void capture(() => fileText(file)); }} />
        </label>
      ) : <>
        <video ref={video} playsInline muted aria-label="الكاميرا" />
        <button type="button" className="attendance-proof-button" disabled={state !== "live"} onClick={() => {
          const live = video.current!;
          void capture(() => (live.videoWidth ? photoText(live, live.videoWidth, live.videoHeight) : Promise.reject(new Error("الكاميرا لم تجهز بعد. أعد المحاولة."))));
        }}><Camera aria-hidden="true" />{state === "live" ? "التقط صورتك" : "جاري تشغيل الكاميرا…"}</button>
      </>}
    </div>
  );
}
