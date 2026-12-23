import type { MyAttendance, PunchProof } from "../api/attendance";
import { currentPosition, type GeoPoint } from "../api/branchLocations";
import { fitImageSize } from "../inventory/itemImage";
import { isOn } from "./attendanceRules";

export type ProofStep = "branch" | "pin" | "photo" | "qr";

/** ما يُطلب من الموظف بعد السحب. لا شيء افتراضياً، والرمز المتغير آخرها لأنه ينتهي خلال دقيقة. */
export function proofSteps(mine: MyAttendance, action: "in" | "out"): ProofStep[] {
  const uses = (key: string) => isOn(mine.settings, key);
  return [
    ...(action === "in" && uses("manualBranch") && !uses("qr") ? ["branch" as const] : []),
    ...(uses("pin") ? ["pin" as const] : []),
    ...(uses("photo") ? ["photo" as const] : []),
    ...(uses("qr") ? ["qr" as const] : []),
  ];
}

/** «Android · Chrome». لا يُرسل إلا عند تفعيل «تسجيل معلومات الجهاز». */
export function deviceText(agent = navigator.userAgent): string {
  const system = /android/i.test(agent) ? "Android" : /iphone|ipad/i.test(agent) ? "iPhone" : /windows/i.test(agent) ? "Windows" : /mac os/i.test(agent) ? "Mac" : "جهاز آخر";
  const browser = /edg\//i.test(agent) ? "Edge" : /samsungbrowser/i.test(agent) ? "Samsung" : /firefox/i.test(agent) ? "Firefox" : /chrome|crios/i.test(agent) ? "Chrome" : /safari/i.test(agent) ? "Safari" : "";
  return [system, browser].filter(Boolean).join(" · ");
}

/** الموقع لحظة التسجيل فقط، وعند تفعيل التحقق منه فقط. */
export const punchPosition = (mine: MyAttendance): Promise<GeoPoint | null> | null => (isOn(mine.settings, "location") ? currentPosition(8000) : null);

/** ما يُجمع بلا سؤال الموظف. undefined: لا شيء مفعّل. */
export function silentProof(mine: MyAttendance, position: GeoPoint | null): PunchProof | undefined {
  const proof: PunchProof = {
    ...(position ? { latitude: position.latitude, longitude: position.longitude, accuracy: position.accuracy ?? undefined } : {}),
    ...(isOn(mine.settings, "deviceInfo") ? { deviceInfo: deviceText() } : {}),
  };
  return Object.keys(proof).length ? proof : undefined;
}

const PHOTO_SIDE = 900;

/** صورة مصغرة JPEG بترميز base64، تكفي للتعرف ولا تثقل الشبكة. */
export async function photoText(source: CanvasImageSource, width: number, height: number): Promise<string> {
  const size = fitImageSize(width, height, PHOTO_SIDE);
  const canvas = Object.assign(document.createElement("canvas"), size);
  const context = canvas.getContext("2d");
  if (!context) throw new Error("تعذر تجهيز الصورة.");
  context.drawImage(source, 0, 0, size.width, size.height);
  return canvas.toDataURL("image/jpeg", 0.8).split(",")[1];
}

export async function fileText(file: File): Promise<string> {
  const bitmap = await createImageBitmap(file).catch(() => { throw new Error("تعذر فتح الصورة. اختر صورة أخرى."); });
  try {
    return await photoText(bitmap, bitmap.width, bitmap.height);
  } finally {
    bitmap.close();
  }
}

export const photoUrl = (base64: string) => `data:image/jpeg;base64,${base64}`;
