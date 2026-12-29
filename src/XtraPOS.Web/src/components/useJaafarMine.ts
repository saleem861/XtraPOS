import { useCallback, useEffect, useMemo, useState } from "react";
import { jaafarApi } from "../api/jaafar";
import type { DeviceSession } from "../types/setup";
import { inBackground } from "./waitingActivity";

/** للشاشة الرئيسية: هل «جعفر» مفتوح لصاحب الجلسة، وكم طلب موظف ينتظر مدير النظام. بلا إنترنت: لا بطاقة. */
export function useJaafarMine(session: DeviceSession) {
  const api = useMemo(() => jaafarApi(session), [session]);
  const [mine, setMine] = useState({ allowed: false, waiting: 0 });
  const load = useCallback(() => inBackground(() => api.mine()).then((value) => setMine({ allowed: value.allowed === true, waiting: value.waiting ?? 0 })).catch(() => undefined), [api]);
  useEffect(() => { void load(); }, [load]);
  return { ...mine, load };
}
