import { useEffect, useLayoutEffect, useRef, useState } from "react";

/**
 * الحفظ التلقائي لمسودات فاتورة الشراء وتحويل البضاعة (طلب المالك 15 ديسمبر 2026: لا يضيع شيء عند انقطاع الكهرباء، ولا بطء).
 * - نسخة فورية على هذا الجهاز (localStorage) مع كل تعديل: لا تنتظر الشبكة، وتبقى بعد انقطاع الكهرباء.
 * - حفظ على الخادم بعد توقف الكتابة لحظات، في الخلفية: لا شاشة انتظار ولا يوقف الإدخال.
 * - كل عمليات الحفظ (التلقائي واليدوي والتثبيت) تمر بطابور واحد فلا يُحفظ مستند مرتين بالتوازي (ولا يُحجز له رقمان).
 */

export const AUTOSAVE_DELAY_MS = 2000;
export const AUTOSAVE_RETRY_MS = 15000;

export type AutosaveState = { kind: "idle" } | { kind: "saving" } | { kind: "saved"; at: Date } | { kind: "failed"; message: string };

export function autosaveText(state: AutosaveState): string {
  switch (state.kind) {
    case "saving":
      return "جارٍ الحفظ التلقائي…";
    case "saved":
      return `حُفظ تلقائياً ${String(state.at.getHours()).padStart(2, "0")}:${String(state.at.getMinutes()).padStart(2, "0")}`;
    case "failed":
      return `لم يُحفظ على الخادم بعد (${state.message}). النسخة محفوظة على هذا الجهاز وسيُعاد المحاولة.`;
    default:
      return "";
  }
}

/** طابور بسيط: كل عملية تبدأ بعد انتهاء السابقة (نجحت أو فشلت). */
export function createSerialQueue() {
  let tail: Promise<unknown> = Promise.resolve();
  return function run<T>(work: () => Promise<T>): Promise<T> {
    const next = tail.then(work, work);
    tail = next.catch(() => undefined);
    return next;
  };
}

export function useSerialQueue() {
  const [queue] = useState(createSerialQueue);
  return queue;
}

export interface DraftBackup<T> {
  savedAt: string;
  data: T;
}

export function readDraftBackup<T>(key: string): DraftBackup<T> | null {
  try {
    const text = window.localStorage.getItem(key);
    if (!text) return null;
    const parsed = JSON.parse(text) as DraftBackup<T>;
    return parsed && typeof parsed === "object" && "data" in parsed ? parsed : null;
  } catch {
    return null;
  }
}

export function writeDraftBackup<T>(key: string, data: T): void {
  try {
    window.localStorage.setItem(key, JSON.stringify({ savedAt: new Date().toISOString(), data } satisfies DraftBackup<T>));
  } catch {
    // مساحة التخزين ممتلئة أو ممنوعة: يبقى الحفظ على الخادم.
  }
}

export function clearDraftBackup(key: string): void {
  try {
    window.localStorage.removeItem(key);
  } catch {
    // لا شيء.
  }
}

/**
 * يستدعي save بعد delay من آخر تغيير في revision، ما دام enabled. فشل الحفظ يعيد المحاولة بعد AUTOSAVE_RETRY_MS
 * (عبر retryKey الذي يغيّره المستدعي).
 */
export function useAutosaveTimer(revision: number, enabled: boolean, save: () => void, delay = AUTOSAVE_DELAY_MS) {
  const latest = useRef(save);
  useLayoutEffect(() => {
    latest.current = save;
  });
  useEffect(() => {
    if (!enabled) return;
    const timer = window.setTimeout(() => latest.current(), delay);
    return () => window.clearTimeout(timer);
  }, [revision, enabled, delay]);
}

export const PURCHASE_BACKUP_KEY = "xtrapos.draft.purchase";
export const TRANSFER_BACKUP_KEY = "xtrapos.draft.transfer";
