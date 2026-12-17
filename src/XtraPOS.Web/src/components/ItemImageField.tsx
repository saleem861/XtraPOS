import { useEffect, useId, useRef, useState } from "react";
import { X } from "lucide-react";
import { prepareItemImage, type PreparedItemImage } from "../inventory/itemImage";

export function ItemImageField({
  onChange,
}: {
  onChange: (image: PreparedItemImage | null) => void;
}) {
  const captureId = useId();
  const fileId = useId();
  const [preview, setPreview] = useState<string | null>(null);
  const [error, setError] = useState("");
  const current = useRef<string | null>(null);

  useEffect(() => () => {
    if (current.current) URL.revokeObjectURL(current.current);
  }, []);

  async function choose(input: HTMLInputElement) {
    const file = input.files?.[0];
    // تفريغ الحقل: اختيار الملف نفسه مرة ثانية يُطلق التغيير من جديد.
    input.value = "";
    if (!file) return;
    setError("");
    try {
      const prepared = await prepareItemImage(file);
      if (current.current) URL.revokeObjectURL(current.current);
      current.current = prepared.previewUrl;
      setPreview(prepared.previewUrl);
      onChange(prepared);
    } catch (caught) {
      setError(caught instanceof Error ? caught.message : "تعذر تجهيز الصورة.");
      onChange(null);
    }
  }

  function clear() {
    if (current.current) URL.revokeObjectURL(current.current);
    current.current = null;
    setPreview(null);
    setError("");
    onChange(null);
  }

  return (
    <div className="item-image-field">
      {preview ? (
        <span className="item-photo-frame">
          <img className="item-image-preview" src={preview} alt="معاينة صورة الصنف" />
          <button type="button" className="item-photo-remove" title="إلغاء الصورة المختارة" aria-label="إلغاء الصورة المختارة" onClick={clear}>
            <X aria-hidden="true" />
          </button>
        </span>
      ) : null}
      <div className="item-image-actions">
        <label className="ghost-button" htmlFor={captureId}>التقاط</label>
        <input id={captureId} type="file" accept="image/*" capture="environment" hidden onChange={(event) => void choose(event.currentTarget)} />
        <label className="ghost-button" htmlFor={fileId}>اختيار ملف</label>
        <input id={fileId} type="file" accept="image/*" hidden onChange={(event) => void choose(event.currentTarget)} />
      </div>
      {error ? <p className="form-error" role="alert">{error}</p> : null}
    </div>
  );
}

export function ItemPhoto({
  load,
  itemId,
  size,
  alt,
  className,
  onRemove,
}: {
  load?: (itemId: string, size: "thumb" | "full") => Promise<Blob>;
  itemId: string;
  size: "thumb" | "full";
  alt: string;
  className: string;
  /** زر ✕ فوق الصورة لحذفها (يظهر فقط حين توجد صورة). */
  onRemove?: () => void;
}) {
  const [url, setUrl] = useState<string | null>(null);
  useEffect(() => {
    if (!load) return undefined;
    let active = true;
    let created = "";
    load(itemId, size)
      .then((blob) => {
        if (!active) return;
        created = URL.createObjectURL(blob);
        setUrl(created);
      })
      .catch(() => {
        if (active) setUrl(null);
      });
    return () => {
      active = false;
      if (created) URL.revokeObjectURL(created);
    };
  }, [load, itemId, size]);
  if (!url) return null;
  if (!onRemove) return <img className={className} src={url} alt={alt} />;
  return (
    <span className="item-photo-frame">
      <img className={className} src={url} alt={alt} />
      <button type="button" className="item-photo-remove" title="حذف صورة الصنف" aria-label="حذف صورة الصنف" onClick={onRemove}>
        <X aria-hidden="true" />
      </button>
    </span>
  );
}
