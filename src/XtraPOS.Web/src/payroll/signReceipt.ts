import type { PayrollClient } from "../api/payroll";
import { enableFingerprint, fingerprintSupported } from "../api/centralHost";
import { confirmFingerprint } from "../attendance/punchFingerprint";
import type { DeviceSession } from "../types/setup";

/** لا توقيع من هنا: السبب للموظف، ولا يُعرض الزر ثم يفشل. */
export class SignUnavailableError extends Error {}

/**
 * توقيع سند استلام: إقرار مستقل ببصمة الهاتف على هذا السند ومبلغه، لا الدخول ولا تفعيل البصمة.
 * من لا بصمة له على هذا الهاتف يفعّلها أولاً، ثم يوقّع ببصمة ثانية مربوطة بالسند.
 */
export async function signReceipt(session: DeviceSession, client: PayrollClient, documentId: string) {
  let options = await client.challenge(documentId);
  if (!options.available) throw new SignUnavailableError("التوقيع بالبصمة غير متاح على هذا الجهاز. افتح «مستحقاتي» من تطبيق VellPOS على هاتفك، أو وقّع على ورقة.");
  if (!options.enabled) {
    if (!(await fingerprintSupported())) throw new SignUnavailableError("هذا الجهاز لا يدعم التوقيع بالبصمة. افتح «مستحقاتي» من هاتفك، أو وقّع على ورقة.");
    await enableFingerprint(session);
    options = await client.challenge(documentId);
  }
  const passkey = await confirmFingerprint(session, options).catch(() => null);
  if (!passkey) throw new Error("لم تُؤكَّد البصمة، فلم يُسجَّل توقيع. أعد المحاولة.");
  return client.sign(documentId, passkey);
}
