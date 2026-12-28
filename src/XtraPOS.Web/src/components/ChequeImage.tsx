import { Camera, ImageUp } from "lucide-react";
import { useEffect, useRef, useState } from "react";
import { isPhoneUi } from "../centralHost/mobile";
import type { SupplierPaymentClient } from "../api/supplierPayments";
import { WaitingText } from "./Waiting";

export interface PreparedImage {
  contentType: string;
  /** base64 بلا بادئة data:. */
  data: string;
  /** للمعاينة قبل الحفظ. */
  preview: string;
}

const MAX_SIDE = 1600;
const MAX_BYTES = 3 * 1024 * 1024;

function readAsDataUrl(blob: Blob): Promise<string> {
  return new Promise((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => resolve(String(reader.result ?? ""));
    reader.onerror = () => reject(reader.error ?? new Error("read failed"));
    reader.readAsDataURL(blob);
  });
}

/** يصغّر صورة الشيك إلى 1600 بكسل JPEG إن أمكن (صور الموبايل كبيرة)، وإلا تُرسل كما هي إن كانت ضمن الحد. */
async function shrink(file: File): Promise<Blob> {
  try {
    if (typeof createImageBitmap !== "function") return file;
    const bitmap = await createImageBitmap(file);
    const scale = Math.min(1, MAX_SIDE / Math.max(bitmap.width, bitmap.height));
    const canvas = document.createElement("canvas");
    canvas.width = Math.max(1, Math.round(bitmap.width * scale));
    canvas.height = Math.max(1, Math.round(bitmap.height * scale));
    const context = canvas.getContext("2d");
    if (!context) return file;
    context.drawImage(bitmap, 0, 0, canvas.width, canvas.height);
    const blob = await new Promise<Blob | null>((resolve) => canvas.toBlob(resolve, "image/jpeg", 0.82));
    return blob && blob.size < file.size ? blob : file;
  } catch {
    return file;
  }
}

export async function prepareImage(file: File): Promise<PreparedImage> {
  if (!/^image\/(jpeg|png|webp)$/i.test(file.type) && !/^image\//i.test(file.type)) throw new Error("اختر ملف صورة.");
  const blob = await shrink(file);
  if (blob.size > MAX_BYTES) throw new Error("الصورة كبيرة جداً (الحد 3 ميغابايت).");
  const contentType = /^image\/(jpeg|png|webp)$/i.test(blob.type) ? blob.type.toLowerCase() : "image/jpeg";
  const url = await readAsDataUrl(blob);
  return { contentType, data: url.slice(url.indexOf(",") + 1), preview: url };
}

/**
 * زر الصورة: على الموبايل «تصوير الشيك» يفتح الكاميرا، وعلى الجهاز «رفع صورة» يختار ملفاً. الصورة اختيارية دائماً.
 */
export function ChequeImageButton({ label, onPicked, onError, disabled }: {
  /** نص بديل (مثلاً «تعديل الصورة»). */
  label?: string;
  onPicked: (image: PreparedImage) => void;
  onError: (message: string) => void;
  disabled?: boolean;
}) {
  const input = useRef<HTMLInputElement>(null);
  const phone = isPhoneUi();
  const Icon = phone ? Camera : ImageUp;
  return (
    <>
      <button type="button" className="cheque-image-button" disabled={disabled} onClick={() => input.current?.click()}>
        <Icon aria-hidden="true" />{label ?? (phone ? "تصوير الشيك" : "رفع صورة")}
      </button>
      <input
        ref={input}
        type="file"
        accept="image/*"
        capture={phone ? "environment" : undefined}
        hidden
        data-testid="cheque-image-input"
        onChange={(event) => {
          const file = event.target.files?.[0];
          event.target.value = "";
          if (!file) return;
          prepareImage(file).then(onPicked).catch((cause: unknown) => onError(cause instanceof Error ? cause.message : "تعذر قراءة الصورة."));
        }}
      />
    </>
  );
}

/** صورة الدفعة المحفوظة على المركز (تُحمَّل عند العرض فقط). */
export function PaymentImage({ client, paymentId, version = 0 }: { client: SupplierPaymentClient; paymentId: string; version?: number }) {
  const [url, setUrl] = useState("");
  const [error, setError] = useState("");
  useEffect(() => {
    let alive = true;
    let created = "";
    setUrl("");
    setError("");
    client.imageUrl(paymentId)
      .then((value) => { created = value; if (alive) setUrl(value); else URL.revokeObjectURL(value); })
      .catch((cause: unknown) => { if (alive) setError(cause instanceof Error ? cause.message : "تعذر تحميل الصورة."); });
    return () => {
      alive = false;
      if (created) URL.revokeObjectURL(created);
    };
  }, [client, paymentId, version]);
  if (error) return <p className="form-error">{error}</p>;
  if (!url) return <WaitingText className="purchase-hint">جاري تحميل الصورة…</WaitingText>;
  return (
    <a href={url} target="_blank" rel="noreferrer" className="cheque-image-view">
      <img src={url} alt="صورة الشيك" />
    </a>
  );
}
