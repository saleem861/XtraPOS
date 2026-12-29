import { useEffect, useState, useSyncExternalStore } from "react";
import { VellRing } from "./VellRing";
import { installWaitingActivity, subscribeWaiting, waitingSnapshot } from "./waitingActivity";

const SHOW_AFTER_MS = 500;

let cached = waitingSnapshot();
function read() {
  const next = waitingSnapshot();
  if (next.userRequests !== cached.userRequests || next.localWaits !== cached.localWaits || next.bridging !== cached.bridging) cached = next;
  return cached;
}

// مؤشر عائم يظهر عند انتظار طلب بدأه المستخدم أكثر من لحظة، ما لم تعرض الشاشة مؤشرها الخاص.
export function GlobalWaiting() {
  useEffect(() => installWaitingActivity(), []);
  const [shown, setShown] = useState(false);
  const { userRequests, localWaits, bridging } = useSyncExternalStore(subscribeWaiting, read, read);
  const pending = userRequests > 0 && localWaits === 0;
  // طلب يتبعه طلب من الضغطة نفسها: المؤشر يبقى بينهما بدل أن يختفي ويعود.
  const between = bridging && localWaits === 0;
  useEffect(() => {
    if (!pending) {
      if (!between) setShown(false);
      return undefined;
    }
    const timer = window.setTimeout(() => setShown(true), SHOW_AFTER_MS);
    return () => window.clearTimeout(timer);
  }, [pending, between]);
  if (!shown) return null;
  return (
    <div className="xp-wait-floating" role="status" aria-live="polite">
      <VellRing />
      <span className="xp-wait-label">يرجى الانتظار…</span>
    </div>
  );
}
