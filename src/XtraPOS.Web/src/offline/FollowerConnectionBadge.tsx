import { Check, CloudUpload, WifiOff } from "lucide-react";
import { useEffect, useSyncExternalStore } from "react";
import { connectionState, subscribeConnection } from "./connection";
import { outboxCounts, refreshOutboxCounts, subscribeOutbox } from "./outbox";

/** نص إشارة الاتصال للجهاز التابع: الحالة، وما ينتظر الإرسال، وما رفضه المركز. */
export function followerConnectionLabel(online: boolean, pending: number, rejected: number): { tone: "connected" | "disconnected"; text: string } {
  const parts = [online ? "متصل بالمركز" : "دون اتصال — يعمل من المحفوظ"];
  if (pending > 0) parts.push(`${pending} بانتظار الإرسال`);
  if (rejected > 0) parts.push(`${rejected} رفضها المركز`);
  return { tone: online ? "connected" : "disconnected", text: parts.join(" · ") };
}

/** إشارة الاتصال في الهيدر للجهاز التابع (بدل إشارة برنامج الفرع التي لا وجود له هنا). */
export function FollowerConnectionBadge({ lastSyncAt }: { lastSyncAt?: string | null }) {
  const connection = useSyncExternalStore(subscribeConnection, connectionState);
  const counts = useSyncExternalStore(subscribeOutbox, outboxCounts);
  useEffect(() => {
    void refreshOutboxCounts();
  }, []);
  const { tone, text } = followerConnectionLabel(connection.online, counts.pending, counts.rejected);
  const title = lastSyncAt ? `${text}\nآخر تحديث للبيانات المحفوظة: ${new Date(lastSyncAt).toLocaleString("ar")}` : text;
  return (
    <span className={`central-link central-link-${tone}`} role="status" title={title}>
      {tone === "connected" && counts.pending === 0 ? <Check aria-hidden="true" /> : null}
      {tone === "connected" && counts.pending > 0 ? <CloudUpload aria-hidden="true" /> : null}
      {tone === "disconnected" ? <WifiOff aria-hidden="true" /> : null}
      {text}
    </span>
  );
}
