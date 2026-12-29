import type { AttendanceClient } from "../api/attendance";
import { inBackground } from "../components/waitingActivity";
import { isPhoneUi } from "../centralHost/mobile";
import { isApplePhone, isInstalledApp } from "../pwa/iosInstall";

/**
 * رنة إشعار على جوال الموظف (المالك 29 ديسمبر 2026): إذن المتصفح مرة واحدة بضغطة، ثم يُجدَّد الاشتراك بصمت مع كل فتح.
 * install: ‏iPhone لا يستقبل الإشعارات إلا من الأيقونة المضافة إلى الشاشة الرئيسية.
 */
export type PhoneAlertState = "off" | "on" | "ask" | "blocked" | "install";

export function phoneAlertState(): PhoneAlertState {
  if (!isPhoneUi()) return "off";
  if (!("serviceWorker" in navigator) || !("PushManager" in window) || typeof Notification === "undefined") return isApplePhone() && !isInstalledApp() ? "install" : "off";
  return Notification.permission === "granted" ? "on" : Notification.permission === "denied" ? "blocked" : "ask";
}

const bytes = (text: string) => Uint8Array.from(atob(text.replace(/-/g, "+").replace(/_/g, "/")), (char) => char.charCodeAt(0));
const same = (left: ArrayBuffer | null | undefined, right: Uint8Array) => {
  const old = left ? new Uint8Array(left) : null;
  return old?.length === right.length && old.every((value, index) => value === right[index]);
};

const linked = new Set<string>();

/** بعد الإذن: يربط هذا الجوال بالموظف الداخل عليه. مرة لكل فتح. */
export async function linkPhone(client: Pick<AttendanceClient, "pushKey" | "pushSubscribe">, owner: string): Promise<void> {
  if (linked.has(owner) || phoneAlertState() !== "on") return;
  linked.add(owner);
  try {
    const registration = await navigator.serviceWorker.ready;
    const key = bytes((await inBackground(() => client.pushKey())).key);
    let subscription = await registration.pushManager.getSubscription();
    if (subscription && !same(subscription.options.applicationServerKey, key)) {
      await subscription.unsubscribe();
      subscription = null;
    }
    subscription ??= await registration.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: key });
    const { endpoint, keys } = subscription.toJSON();
    await inBackground(() => client.pushSubscribe({ endpoint: endpoint ?? "", p256dh: keys?.p256dh ?? "", auth: keys?.auth ?? "" }));
  } catch (failure) {
    linked.delete(owner);
    throw failure;
  }
}
