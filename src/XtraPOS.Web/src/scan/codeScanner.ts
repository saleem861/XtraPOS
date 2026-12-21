// مسح الباركود و QR بكاميرا الهاتف (طلب المالك 19 ديسمبر 2026): زر كاميرا بجانب خانات رقم الصنف والبحث في الهاتف.
// القراءة بـ BarcodeDetector المدمج في المتصفح إن كان يقرأ الباركود العادي (Android Chrome)، وإلا بمكتبة zxing-wasm
// (MIT) التي تُحمَّل من موقعنا نفسه عند أول مسح فقط (iPhone وغيره)، فلا تعتمد على أي موقع خارجي.

import wasmUrl from "zxing-wasm/reader/zxing_reader.wasm?url";
import { isPhoneUi } from "../centralHost/mobile";

/** الأنواع المقروءة: باركود المنتجات (EAN/UPC) والباركود الصناعي الشائع و QR. */
const NATIVE_FORMATS = ["ean_13", "ean_8", "upc_a", "upc_e", "code_128", "code_39", "code_93", "itf", "codabar", "qr_code", "data_matrix"];
const ZXING_FORMATS = ["EANUPC", "Code128", "Code39", "Code93", "ITF", "Codabar", "QRCode", "DataMatrix"] as const;

interface Detector {
  detect: (source: CanvasImageSource) => Promise<{ rawValue: string }[]>;
}

type FrameReader = (video: HTMLVideoElement) => Promise<string>;

async function nativeReader(): Promise<FrameReader | null> {
  const Native = (globalThis as { BarcodeDetector?: { new (options: { formats: string[] }): Detector; getSupportedFormats?: () => Promise<string[]> } }).BarcodeDetector;
  if (!Native) return null;
  try {
    const supported = (await Native.getSupportedFormats?.()) ?? [];
    // بعض الأجهزة تقرأ QR فقط؛ نحتاج باركود المنتجات أيضاً وإلا نستعمل zxing.
    if (!supported.includes("ean_13") || !supported.includes("qr_code")) return null;
    const detector = new Native({ formats: NATIVE_FORMATS.filter((format) => supported.includes(format)) });
    return async (video) => (await detector.detect(video))[0]?.rawValue ?? "";
  } catch {
    return null;
  }
}

let zxingLoading: Promise<FrameReader> | null = null;

function zxingReader(): Promise<FrameReader> {
  zxingLoading ??= (async () => {
    const zxing = await import("zxing-wasm/reader");
    zxing.prepareZXingModule({
      overrides: { locateFile: (path: string, prefix: string) => (path.endsWith(".wasm") ? wasmUrl : prefix + path) },
    });
    const canvas = document.createElement("canvas");
    const context = canvas.getContext("2d", { willReadFrequently: true });
    if (!context) throw new Error("no-canvas");
    return async (video: HTMLVideoElement) => {
      // نقرأ وسط الصورة فقط (حيث الإطار الظاهر)، بحجم مصغّر يبقي القراءة سريعة على الهواتف الضعيفة.
      const width = video.videoWidth;
      const height = video.videoHeight;
      const cropWidth = Math.round(width * 0.9);
      const cropHeight = Math.round(Math.min(height * 0.9, cropWidth * 0.8));
      const scale = Math.min(1, 900 / Math.max(cropWidth, cropHeight));
      canvas.width = Math.round(cropWidth * scale);
      canvas.height = Math.round(cropHeight * scale);
      context.drawImage(video, (width - cropWidth) / 2, (height - cropHeight) / 2, cropWidth, cropHeight, 0, 0, canvas.width, canvas.height);
      const results = await zxing.readBarcodes(context.getImageData(0, 0, canvas.width, canvas.height), {
        formats: [...ZXING_FORMATS],
        tryHarder: true,
        maxNumberOfSymbols: 1,
      });
      return results.find((result) => result.isValid)?.text ?? "";
    };
  })();
  zxingLoading.catch(() => { zxingLoading = null; });
  return zxingLoading;
}

/** يحمّل قارئ الباركود مسبقاً (حيث لا قارئ مدمج في المتصفح)، فيُحفظ على الجهاز ويعمل المسح دون اتصال. */
export async function preloadScanner(): Promise<void> {
  if (!scanAvailable() || (await nativeReader())) return;
  await Promise.all([zxingReader(), fetch(wasmUrl)]);
}

export function cameraAvailable() {
  return typeof navigator !== "undefined" && typeof navigator.mediaDevices?.getUserMedia === "function";
}

/** زر الكاميرا يظهر في واجهة الهاتف فقط وحين يسمح المتصفح بالكاميرا. */
export function scanAvailable() {
  return isPhoneUi() && cameraAvailable();
}

/** النص المقروء كما يُكتب في خانة الصنف: بلا مسافات أو أسطر زائدة. */
export function cleanScannedText(text: string) {
  return text.replace(/[\r\n\t]+/g, " ").trim();
}

export interface CodeScan {
  stop: () => void;
  /** إضاءة الفلاش إن كانت الكاميرا تدعمها. */
  torch: ((on: boolean) => Promise<boolean>) | null;
}

/**
 * يشغّل الكاميرا الخلفية في عنصر الفيديو ويقرأ حتى أول رمز ثم يسلّمه مرة واحدة.
 * يرمي خطأ إن رُفض إذن الكاميرا أو لم توجد أو تعذر تحميل القارئ.
 */
export async function startCodeScan(video: HTMLVideoElement, onText: (text: string) => void, signal?: AbortSignal): Promise<CodeScan> {
  const stream = await navigator.mediaDevices.getUserMedia({
    video: { facingMode: { ideal: "environment" }, width: { ideal: 1920 }, height: { ideal: 1080 } },
    audio: false,
  });
  if (signal?.aborted) {
    // أُغلقت النافذة قبل أن تفتح الكاميرا: لا نلمس عنصر الفيديو.
    for (const track of stream.getTracks()) track.stop();
    throw new DOMException("closed", "AbortError");
  }
  let stopped = false;
  let timer = 0;
  const stop = () => {
    stopped = true;
    window.clearTimeout(timer);
    for (const track of stream.getTracks()) track.stop();
    // فتح سابق أُلغي قد ينتهي بعد فتح أحدث على العنصر نفسه: لا نفصل كاميرا غيرنا.
    if (video.srcObject === stream) video.srcObject = null;
  };
  try {
    video.srcObject = stream;
    video.setAttribute("playsinline", "true");
    video.muted = true;
    await video.play().catch(() => undefined);
    const track = stream.getVideoTracks()[0];
    // تركيز تلقائي مستمر حيث يدعمه الجهاز: الباركود الصغير يحتاجه.
    try {
      const capabilities = (track?.getCapabilities?.() ?? {}) as { focusMode?: string[] };
      if (capabilities.focusMode?.includes("continuous")) await track.applyConstraints({ advanced: [{ focusMode: "continuous" } as MediaTrackConstraintSet] });
    } catch {
      // ليس مهماً.
    }
    const read = (await nativeReader()) ?? (await zxingReader());
    let busy = false;
    const tick = async () => {
      if (stopped) return;
      if (!busy && video.readyState >= 2 && video.videoWidth > 0) {
        busy = true;
        try {
          const text = cleanScannedText(await read(video));
          if (text && !stopped) {
            stop();
            onText(text);
            return;
          }
        } catch {
          // إطار لم يُقرأ: نجرب التالي.
        } finally {
          busy = false;
        }
      }
      if (!stopped) timer = window.setTimeout(() => void tick(), 120);
    };
    void tick();
    const capabilities = (track?.getCapabilities?.() ?? {}) as { torch?: boolean };
    const torch = capabilities.torch
      ? async (on: boolean) => {
        try {
          await track.applyConstraints({ advanced: [{ torch: on } as MediaTrackConstraintSet] });
          return true;
        } catch {
          return false;
        }
      }
      : null;
    return { stop, torch };
  } catch (failure) {
    stop();
    throw failure;
  }
}
