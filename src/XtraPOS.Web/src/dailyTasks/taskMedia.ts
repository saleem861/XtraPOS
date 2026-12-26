import { fitImageSize } from "../inventory/itemImage";

export interface Captured { data: string; type: string; thumb: string | null; video: boolean }

const PHOTO_SIDE = 1600;
const THUMB_SIDE = 240;
export const VIDEO_SECONDS = 30;
/** نصف دقيقة تبقى دون 5 ميغابايت، وهي كافية للمراجعة. */
export const VIDEO_BITS = 1_100_000;
export const MAX_VIDEO_BYTES = 6 * 1024 * 1024;

function jpeg(source: CanvasImageSource, width: number, height: number, side: number, quality: number): string {
  const size = fitImageSize(width, height, side);
  const canvas = Object.assign(document.createElement("canvas"), size);
  const context = canvas.getContext("2d");
  if (!context) throw new Error("تعذر تجهيز الصورة.");
  context.drawImage(source, 0, 0, size.width, size.height);
  return canvas.toDataURL("image/jpeg", quality).split(",")[1];
}

export const photoOf = (source: CanvasImageSource, width: number, height: number): Captured => ({
  data: jpeg(source, width, height, PHOTO_SIDE, 0.8), type: "image/jpeg", thumb: jpeg(source, width, height, THUMB_SIDE, 0.7), video: false,
});

export async function photoFromFile(file: File): Promise<Captured> {
  const bitmap = await createImageBitmap(file).catch(() => { throw new Error("تعذر فتح الصورة. اختر صورة أخرى."); });
  try { return photoOf(bitmap, bitmap.width, bitmap.height); } finally { bitmap.close(); }
}

export function base64Of(blob: Blob): Promise<string> {
  return new Promise((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => resolve(String(reader.result).split(",")[1] ?? "");
    reader.onerror = () => reject(new Error("تعذر قراءة الملف."));
    reader.readAsDataURL(blob);
  });
}

export const thumbOf = (video: HTMLVideoElement): string | null => {
  try { return video.videoWidth ? jpeg(video, video.videoWidth, video.videoHeight, THUMB_SIDE, 0.7) : null; } catch { return null; }
};

/** iPhone يسجل mp4 وحده، وغيره webm. */
export const videoType = () => (typeof MediaRecorder === "undefined" ? null : ["video/mp4", "video/webm;codecs=vp8", "video/webm"].find((type) => MediaRecorder.isTypeSupported(type)) ?? null);

export const dataUrl = (type: string, base64: string) => `data:${type.split(";")[0]};base64,${base64}`;
