import { useEffect, useId, useRef, useState } from "react";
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

  async function choose(file: File | undefined) {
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

  return (
    <div className="item-image-field">
      {preview ? <img className="item-image-preview" src={preview} alt="معاينة صورة الصنف" /> : null}
      <div className="item-image-actions">
        <label className="ghost-button" htmlFor={captureId}>التقاط</label>
        <input id={captureId} type="file" accept="image/*" capture="environment" hidden onChange={(event) => void choose(event.target.files?.[0])} />
        <label className="ghost-button" htmlFor={fileId}>اختيار ملف</label>
        <input id={fileId} type="file" accept="image/*" hidden onChange={(event) => void choose(event.target.files?.[0])} />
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
}: {
  load?: (itemId: string, size: "thumb" | "full") => Promise<Blob>;
  itemId: string;
  size: "thumb" | "full";
  alt: string;
  className: string;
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
  return <img className={className} src={url} alt={alt} />;
}
