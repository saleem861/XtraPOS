// «مسح الرمز» من بطاقة العضوية (19 ديسمبر 2026): الزبون فتح بطاقته ببصمته، فيمسح بكاميرا هاتفه رمز شاشة الزبون
// وتصل بطاقته ذلك الكاشير بلا بصمة ثانية. يعمل في المتصفح وفي الأيقونة المثبتة (على iPhone أيضاً).
// القراءة بـ BarcodeDetector إن وُجد، وإلا بمكتبة jsQR المرفقة مع الموقع (public/vendor/jsQR.js، Apache-2.0).

export interface DisplayCode {
  token: string;
  stamp: string;
}

/** رمز شاشة الزبون: رابط ‎/membership/card/{token}?s={stamp}‎ (أو الرابط القديم ‎/membership/counter/‎). */
export function parseDisplayCode(text: string | null | undefined): DisplayCode | null {
  let url: URL;
  try {
    url = new URL((text ?? "").trim());
  } catch {
    return null;
  }
  const match = /^\/membership\/(?:card|counter)\/([A-Za-z0-9_-]{8,128})\/?$/.exec(url.pathname);
  if (!match) return null;
  return { token: match[1], stamp: url.searchParams.get("s") ?? "" };
}

type JsQr = (data: Uint8ClampedArray, width: number, height: number, options?: { inversionAttempts?: string }) => { data: string } | null;
interface Detector {
  detect: (source: CanvasImageSource) => Promise<{ rawValue: string }[]>;
}

let jsQrLoading: Promise<JsQr | null> | null = null;
function loadJsQr(): Promise<JsQr | null> {
  const ready = (globalThis as { jsQR?: JsQr }).jsQR;
  if (ready) return Promise.resolve(ready);
  jsQrLoading ??= new Promise<JsQr | null>((resolve) => {
    const script = document.createElement("script");
    script.src = "/vendor/jsQR.js";
    script.async = true;
    script.onload = () => resolve((globalThis as { jsQR?: JsQr }).jsQR ?? null);
    script.onerror = () => { jsQrLoading = null; resolve(null); };
    document.head.appendChild(script);
  });
  return jsQrLoading;
}

async function nativeDetector(): Promise<Detector | null> {
  const Native = (globalThis as { BarcodeDetector?: { new (options: { formats: string[] }): Detector; getSupportedFormats?: () => Promise<string[]> } }).BarcodeDetector;
  if (!Native) return null;
  try {
    const formats = await Native.getSupportedFormats?.();
    if (formats && !formats.includes("qr_code")) return null;
    return new Native({ formats: ["qr_code"] });
  } catch {
    return null;
  }
}

export function cameraSupported() {
  return typeof navigator !== "undefined" && typeof navigator.mediaDevices?.getUserMedia === "function";
}

/**
 * يشغّل الكاميرا الخلفية في عنصر الفيديو ويقرأ الرموز حتى يُستدعى الإيقاف. كل نص مقروء يُسلَّم مرة (لا يتكرر النص نفسه تباعاً).
 * يرمي خطأ إن رفض الزبون الكاميرا أو لم توجد.
 */
export async function startDisplayScan(video: HTMLVideoElement, onText: (text: string) => void): Promise<() => void> {
  const stream = await navigator.mediaDevices.getUserMedia({ video: { facingMode: { ideal: "environment" }, width: { ideal: 1280 }, height: { ideal: 720 } }, audio: false });
  let stopped = false;
  const stop = () => {
    stopped = true;
    for (const track of stream.getTracks()) track.stop();
    video.srcObject = null;
  };
  try {
    video.srcObject = stream;
    video.setAttribute("playsinline", "true");
    video.muted = true;
    await video.play().catch(() => undefined);
    const detector = await nativeDetector();
    const jsQr = detector ? null : await loadJsQr();
    if (!detector && !jsQr) throw new Error("no-reader");
    const canvas = document.createElement("canvas");
    const context = jsQr ? canvas.getContext("2d", { willReadFrequently: true }) : null;
    let last = "";
    let busy = false;
    const tick = async () => {
      if (stopped) return;
      if (!busy && video.readyState >= 2 && video.videoWidth > 0) {
        busy = true;
        try {
          let text = "";
          if (detector) {
            text = (await detector.detect(video))[0]?.rawValue ?? "";
          } else if (jsQr && context) {
            // إطار مصغّر يكفي لرمز الشاشة ويبقي القراءة سريعة على الهواتف الضعيفة.
            const scale = Math.min(1, 640 / Math.max(video.videoWidth, video.videoHeight));
            canvas.width = Math.round(video.videoWidth * scale);
            canvas.height = Math.round(video.videoHeight * scale);
            context.drawImage(video, 0, 0, canvas.width, canvas.height);
            const frame = context.getImageData(0, 0, canvas.width, canvas.height);
            text = jsQr(frame.data, frame.width, frame.height, { inversionAttempts: "dontInvert" })?.data ?? "";
          }
          if (text && text !== last && !stopped) {
            last = text;
            onText(text);
          }
        } catch {
          // إطار لم يُقرأ: نجرب التالي.
        } finally {
          busy = false;
        }
      }
      if (!stopped) window.setTimeout(() => void tick(), 180);
    };
    void tick();
    return stop;
  } catch (failure) {
    stop();
    throw failure;
  }
}
