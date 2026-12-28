import { useEffect, useRef } from "react";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { isOnline, subscribeConnection } from "./connection";
import { confirmUserOnline, saveSignedIn } from "./offlineLogin";
import { inBackground } from "../components/waitingActivity";

export const RECONNECT_LOGIN_MESSAGE = "عاد الاتصال بالمركز. سجّل الدخول ليُرسل البرنامج الفواتير المحفوظة على هذا الجهاز.";

/**
 * عاد الاتصال بعد دخول دون اتصال: إن بقيت جلسة المركز صالحة تتجدد مدة الدخول دون اتصال،
 * وإن انتهت يُطلب الدخول لإرسال الفواتير المحفوظة باسم صحيح.
 */
export function useFollowerReconnect(
  session: DeviceSession | null,
  readUser: (session: DeviceSession) => Promise<CurrentUser | null>,
  onSignedOut: (session: DeviceSession) => void,
): void {
  const latest = useRef({ readUser, onSignedOut });
  useEffect(() => {
    latest.current = { readUser, onSignedOut };
  });
  useEffect(() => {
    if (!session) return;
    let wasOnline = isOnline();
    let stopped = false;
    const unsubscribe = subscribeConnection(() => {
      const online = isOnline();
      if (online && !wasOnline) {
        void inBackground(() => latest.current.readUser(session)).then(async (current) => {
          if (stopped) return;
          if (current) {
            await confirmUserOnline(session.deviceId, current).catch(() => undefined);
            return;
          }
          await saveSignedIn(session.deviceId, null).catch(() => undefined);
          if (!stopped) latest.current.onSignedOut(session);
        }).catch(() => undefined);
      }
      wasOnline = online;
    });
    return () => {
      stopped = true;
      unsubscribe();
    };
  }, [session]);
}
