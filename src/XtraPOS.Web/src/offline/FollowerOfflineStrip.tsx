import { CloudUpload, Download, TriangleAlert, WifiOff } from "lucide-react";
import { useEffect, useState, useSyncExternalStore } from "react";
import { localTransferOutboxCount, subscribeTransferOutbox } from "../inventory/transferOutbox";
import { connectionState, subscribeConnection } from "./connection";
import { followerConnectionLabel } from "./FollowerConnectionBadge";
import { screenWorksOffline, subscribeWorksOffline } from "./worksOffline";
import { outboxCounts, refreshOutboxCounts, subscribeOutbox } from "./outbox";

export const PREPARING_TEXT = "جاري حفظ الأصناف والأسعار والزبائن على هذا الجهاز ليعمل دون اتصال…";

/**
 * الهاتف: شريط رفيع تحت الهيدر (الهيدر يبقى كما هو، طلب المالك 19 ديسمبر)، يظهر فقط حين يوجد ما يقال:
 * دون اتصال، أو عمليات تنتظر الإرسال أو رفضها المركز، أو أول حفظ للبيانات لم يكتمل بعد.
 */
export function FollowerOfflineStrip({ lastSyncAt, signedIn }: { lastSyncAt: string | null; signedIn: boolean }) {
  const connection = useSyncExternalStore(subscribeConnection, connectionState);
  const quiet = useSyncExternalStore(subscribeWorksOffline, screenWorksOffline);
  const counts = useSyncExternalStore(subscribeOutbox, outboxCounts);
  const [transfers, setTransfers] = useState(localTransferOutboxCount);
  useEffect(() => {
    void refreshOutboxCounts();
    return subscribeTransferOutbox(() => setTransfers(localTransferOutboxCount()));
  }, []);
  const pending = counts.pending + transfers;
  if (connection.online && pending === 0 && counts.rejected === 0) {
    if (!signedIn || lastSyncAt) return null;
    return <p className="follower-strip is-preparing" role="status"><Download aria-hidden="true" />{PREPARING_TEXT}</p>;
  }
  const { tone, text } = followerConnectionLabel(connection.online, pending, counts.rejected, quiet);
  if (!text) return null;
  const Icon = tone === "disconnected" ? WifiOff : counts.rejected > 0 ? TriangleAlert : CloudUpload;
  return <p className={`follower-strip is-${counts.rejected > 0 ? "rejected" : tone}`} role="status"><Icon aria-hidden="true" />{text}</p>;
}
