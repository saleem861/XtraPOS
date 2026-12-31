import { Check, CloudUpload, WifiOff } from "lucide-react";
import { useEffect, useState, useSyncExternalStore } from "react";
import { localTransferOutboxCount, subscribeTransferOutbox } from "../inventory/transferOutbox";
import { connectionState, subscribeConnection } from "./connection";
import { screenWorksOffline, subscribeWorksOffline } from "./worksOffline";
import { outboxCounts, refreshOutboxCounts, subscribeOutbox } from "./outbox";

/** نص إشارة الاتصال للجهاز التابع: الحالة، وما ينتظر الإرسال، وما رفضه المركز. quiet: شاشة تعمل دون اتصال، فلا يُذكر الانقطاع. */
export function followerConnectionLabel(online: boolean, pending: number, rejected: number, quiet = false): { tone: "connected" | "disconnected"; text: string } {
  const parts = online ? ["متصل بالمركز"] : quiet ? [] : ["دون اتصال — يعمل من المحفوظ"];
  if (pending > 0) parts.push(`${pending} بانتظار الإرسال`);
  if (rejected > 0) parts.push(`${rejected} رفضها المركز`);
  return { tone: online || quiet ? "connected" : "disconnected", text: parts.join(" · ") };
}

/** إشارة الاتصال في الهيدر للجهاز التابع (بدل إشارة برنامج الفرع التي لا وجود له هنا). */
export function FollowerConnectionBadge({ lastSyncAt }: { lastSyncAt?: string | null }) {
  const connection = useSyncExternalStore(subscribeConnection, connectionState);
  const quiet = useSyncExternalStore(subscribeWorksOffline, screenWorksOffline);
  const counts = useSyncExternalStore(subscribeOutbox, outboxCounts);
  // تحويلات قديمة في صندوقها (inventory/transferOutbox.ts) خارج طابور الجهاز: تُحسب مع ما ينتظر الإرسال.
  const [transfers, setTransfers] = useState(localTransferOutboxCount);
  useEffect(() => {
    void refreshOutboxCounts();
    return subscribeTransferOutbox(() => setTransfers(localTransferOutboxCount()));
  }, []);
  const pending = counts.pending + transfers;
  const { tone, text } = followerConnectionLabel(connection.online, pending, counts.rejected, quiet);
  if (!text) return null;
  const title = lastSyncAt ? `${text}\nآخر تحديث للبيانات المحفوظة: ${new Date(lastSyncAt).toLocaleString("ar")}` : text;
  return (
    <span className={`central-link central-link-${tone}`} role="status" title={title}>
      {tone === "connected" && pending === 0 ? <Check aria-hidden="true" /> : null}
      {tone === "connected" && pending > 0 ? <CloudUpload aria-hidden="true" /> : null}
      {tone === "disconnected" ? <WifiOff aria-hidden="true" /> : null}
      <span className="central-link-text">{text}</span>
    </span>
  );
}
