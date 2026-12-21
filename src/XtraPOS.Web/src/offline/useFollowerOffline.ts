import { useEffect, useRef, useState } from "react";
import type { DeviceSession } from "../types/setup";
import { isOnline, startConnectionWatch, subscribeConnection } from "./connection";
import { installOfflineGuard } from "./onlineRequired";
import { flushOutbox, refreshOutboxCounts, registerOutboxSender } from "./outbox";
import { loadNextSaleNumber, SALE_KIND, saleSender } from "./offlineSale";
import { itemPageLoader, readSyncMark, syncItems, type ItemPageLoader } from "./snapshot";

const RESYNC_MS = 30 * 60_000;

/**
 * تشغيل العمل دون اتصال للجهاز التابع: مراقبة الاتصال، ونافذة «تحتاج اتصالاً»، وتحديث النسخة المحفوظة
 * (عند البدء، وكل 30 دقيقة، وعند عودة الاتصال)، وإرسال الطابور عند عودة الاتصال.
 * يعيد وقت آخر تحديث للبيانات المحفوظة.
 */
export function useFollowerOffline(session: DeviceSession | null, signedIn: boolean, loader?: ItemPageLoader): string | null {
  const [lastSyncAt, setLastSyncAt] = useState<string | null>(null);
  const follower = Boolean(session?.follower);
  // الجلسة نفسها قد تُنسخ مع كل تغيير في الشاشة: التحديث يتبع الجهاز لا نسخة الكائن.
  const deviceId = follower ? session?.deviceId ?? null : null;
  const current = useRef(session);
  useEffect(() => {
    current.current = session;
  });

  useEffect(() => {
    if (!follower) return;
    const removeGuard = installOfflineGuard();
    const stopWatch = startConnectionWatch();
    return () => {
      stopWatch();
      removeGuard();
    };
  }, [follower]);

  useEffect(() => {
    if (!deviceId) return;
    void readSyncMark("items").then((mark) => setLastSyncAt(mark?.syncedAt ?? null));
    void refreshOutboxCounts();
  }, [deviceId]);

  useEffect(() => {
    if (!deviceId || !signedIn || !current.current) return;
    const session = current.current;
    const load = loader ?? itemPageLoader(session);
    // الفواتير المحفوظة دون اتصال تُرسل بجلسة هذا الجهاز.
    const removeSender = registerOutboxSender(SALE_KIND, saleSender(session));
    let running = false;
    let wasOnline = isOnline();
    const sync = async () => {
      if (running || !isOnline()) return;
      running = true;
      try {
        await flushOutbox();
        const mark = await syncItems(load);
        setLastSyncAt(mark.syncedAt);
        // رقم الفاتورة التالي لهذه النقطة: ترقيم فواتير دون اتصال بالتسلسل نفسه.
        await loadNextSaleNumber(session).catch(() => undefined);
      } catch {
        // تبقى النسخة السابقة؛ المحاولة التالية عند عودة الاتصال أو بعد 30 دقيقة.
      } finally {
        running = false;
      }
    };
    void sync();
    const timer = window.setInterval(() => void sync(), RESYNC_MS);
    const unsubscribe = subscribeConnection(() => {
      const online = isOnline();
      if (online && !wasOnline) void sync();
      wasOnline = online;
    });
    return () => {
      window.clearInterval(timer);
      unsubscribe();
      removeSender();
    };
  }, [deviceId, signedIn, loader]);

  return follower ? lastSyncAt : null;
}
