export const FULL_SIDE = 1200;
export const THUMB_SIDE = 240;

export function fitImageSize(width: number, height: number, maxSide: number): { width: number; height: number } {
  if (width <= 0 || height <= 0 || maxSide <= 0) {
    throw new Error("أبعاد الصورة غير صالحة.");
  }
  const longest = Math.max(width, height);
  if (longest <= maxSide) {
    return { width, height };
  }
  const scale = maxSide / longest;
  return {
    width: Math.max(1, Math.round(width * scale)),
    height: Math.max(1, Math.round(height * scale)),
  };
}

export interface PreparedItemImage {
  full: Blob;
  thumb: Blob;
  width: number;
  height: number;
  previewUrl: string;
}

export async function prepareItemImage(file: File): Promise<PreparedItemImage> {
  const bitmap = await createImageBitmap(file);
  try {
    const fullSize = fitImageSize(bitmap.width, bitmap.height, FULL_SIDE);
    const thumbSize = fitImageSize(bitmap.width, bitmap.height, THUMB_SIDE);
    const full = await drawJpeg(bitmap, fullSize.width, fullSize.height, 0.85);
    const thumb = await drawJpeg(bitmap, thumbSize.width, thumbSize.height, 0.8);
    return { full, thumb, width: fullSize.width, height: fullSize.height, previewUrl: URL.createObjectURL(full) };
  } finally {
    bitmap.close();
  }
}

function drawJpeg(source: CanvasImageSource, width: number, height: number, quality: number): Promise<Blob> {
  const canvas = document.createElement("canvas");
  canvas.width = width;
  canvas.height = height;
  const context = canvas.getContext("2d");
  if (!context) {
    return Promise.reject(new Error("تعذر تجهيز الصورة."));
  }
  context.drawImage(source, 0, 0, width, height);
  return new Promise((resolve, reject) => {
    canvas.toBlob(
      (blob) => (blob ? resolve(blob) : reject(new Error("تعذر تجهيز الصورة."))),
      "image/jpeg",
      quality,
    );
  });
}

export async function itemImageBody(image: PreparedItemImage): Promise<{
  contentType: string;
  fullImage: string;
  thumbImage: string;
  fullWidth: number;
  fullHeight: number;
}> {
  return {
    contentType: "image/jpeg",
    fullImage: await blobToBase64(image.full),
    thumbImage: await blobToBase64(image.thumb),
    fullWidth: image.width,
    fullHeight: image.height,
  };
}

function blobToBase64(blob: Blob): Promise<string> {
  return new Promise((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => {
      const value = String(reader.result ?? "");
      resolve(value.slice(value.indexOf(",") + 1));
    };
    reader.onerror = () => reject(new Error("تعذر قراءة الصورة."));
    reader.readAsDataURL(blob);
  });
}
