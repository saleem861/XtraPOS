import { useEffect } from "react";

/**
 * قاعدة المالك (31 ديسمبر 2026): انقطاع الاتصال لا يظهر إلا في الشاشات التي تتطلب الاتصال.
 * شاشة البيع تبيع من المحفوظ، فلا تُظهر «دون اتصال» ولا النافذة العامة؛ ما يحتاج المركز داخلها
 * (مراجعة المبيعات، الجرار، الآجل...) نافذة مستقلة تعود معها الرسالة.
 */
let screens = 0;
const listeners = new Set<() => void>();

function change(by: number) {
  screens += by;
  for (const listener of listeners) listener();
}

export function screenWorksOffline(): boolean {
  return screens > 0;
}

export function subscribeWorksOffline(listener: () => void): () => void {
  listeners.add(listener);
  return () => { listeners.delete(listener); };
}

/** تعلنها الشاشة ما دامت ظاهرة وتعمل دون اتصال. */
export function useWorksOffline(active: boolean): void {
  useEffect(() => {
    if (!active) return undefined;
    change(1);
    return () => change(-1);
  }, [active]);
}
