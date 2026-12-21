import { useEffect, useRef, useState } from "react";
import type { DeviceSession } from "../types/setup";
import { listenForBackgroundUpload, refreshUploadGrant, saveBackgroundDevice } from "./backgroundUpload";
import { isOnline, startConnectionWatch, subscribeConnection } from "./connection";
import { requestPersistentStorage, saveAppShell } from "./deviceReady";
import { installOfflineGuard } from "./onlineRequired";
import { flushOutbox, refreshOutboxCounts, registerOutboxSender } from "./outbox";
import { loadNextSaleNumber, SALE_KIND, saleSender } from "./offlineSale";
import { TRANSFER_RECEIVE_KIND, TRANSFER_SEND_KIND, transferReceiveSender, transferSendSender } from "./offlineTransfers";
import { CUSTOMER_KIND, customerPageLoader, customerSender, MEMBERSHIP_EXCEPTION_KIND, membershipExceptionSender, syncCustomerLists, syncCustomers } from "./offlineCustomers";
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
    if (current.current) void saveBackgroundDevice(current.current).catch(() => undefined);
    // ما يرسله عامل الخدمة في الخلفية يُحدِّث «ينتظر الإرسال» هنا.
    return listenForBackgroundUpload(() => void refreshOutboxCounts());
  }, [deviceId]);

  useEffect(() => {
    if (!deviceId || !signedIn || !current.current) return;
    const session = current.current;
    const load = loader ?? itemPageLoader(session);
    const customerLoad = customerPageLoader(session);
    // الفواتير المحفوظة دون اتصال تُرسل بجلسة هذا الجهاز.
    const removeSenders = [
      registerOutboxSender(SALE_KIND, saleSender(session)),
      // الزبون الجديد يُرسل قبل فواتيره (ترتيب الطابور)، و«تخطي العضوية» بعده.
      registerOutboxSender(CUSTOMER_KIND, customerSender(session)),
      registerOutboxSender(MEMBERSHIP_EXCEPTION_KIND, membershipExceptionSender(session)),
      registerOutboxSender(TRANSFER_RECEIVE_KIND, transferReceiveSender(session)),
      registerOutboxSender(TRANSFER_SEND_KIND, transferSendSender(session)),
    ];
    let running = false;
    let syncedAt = 0;
    let shellSaved = false;
    let wasOnline = isOnline();
    const sync = async () => {
      if (running || !isOnline()) return;
      running = true;
      try {
        // إذن الرفع في الخلفية يُجدَّد مع كل دخول متصل (يبقى السابق إن كان الدخول دون اتصال).
        await saveBackgroundDevice(session).catch(() => undefined);
        await refreshUploadGrant(session).catch(() => false);
        await flushOutbox();
        const mark = await syncItems(load);
        // رقم الفاتورة التالي لهذه النقطة: ترقيم فواتير دون اتصال بالتسلسل نفسه.
        await loadNextSaleNumber(session).catch(() => undefined);
        // الزبائن: بعد الطابور، فيصل من سُجّل دون اتصال قبل أن تُستبدل النسخة.
        await syncCustomers(customerLoad).catch(() => undefined);
        await syncCustomerLists(session).catch(() => undefined);
        // صفحة البرنامج نفسها: مرة في كل فتح.
        shellSaved = shellSaved || await saveAppShell().catch(() => false);
        syncedAt = Date.now();
        setLastSyncAt(mark.syncedAt);
      } catch {
        // تبقى النسخة السابقة؛ المحاولة التالية عند عودة الاتصال أو بعد 30 دقيقة.
      } finally {
        running = false;
      }
    };
    void requestPersistentStorage();
    void sync();
    // الهاتف يوقف المؤقتات والتطبيق في الخلفية: عند الرجوع إليه تُحدَّث النسخة إن مضى وقتها.
    const onVisible = () => {
      if (document.visibilityState === "visible" && Date.now() - syncedAt >= RESYNC_MS) void sync();
    };
    document.addEventListener("visibilitychange", onVisible);
    const timer = window.setInterval(() => void sync(), RESYNC_MS);
    const unsubscribe = subscribeConnection(() => {
      const online = isOnline();
      if (online && !wasOnline) void sync();
      wasOnline = online;
    });
    return () => {
      window.clearInterval(timer);
      document.removeEventListener("visibilitychange", onVisible);
      unsubscribe();
      for (const remove of removeSenders) remove();
    };
  }, [deviceId, signedIn, loader]);

  return follower ? lastSyncAt : null;
}
