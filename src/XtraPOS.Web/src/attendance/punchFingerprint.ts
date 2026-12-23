import type { PasskeyOptions, PunchPasskey } from "../api/attendance";
import { enableFingerprint, fingerprintSupported, fromBase64Url, toBase64Url } from "../api/centralHost";
import { isPhoneUi } from "../centralHost/mobile";
import type { DeviceSession } from "../types/setup";

/** لم تُؤكَّد البصمة: لا تُرسل الحركة، ويُعرض على الموظف تفعيلها من جديد. */
export class FingerprintError extends Error {}

/**
 * تأكيد الحركة ببصمة الهاتف. أول مرة على هاتف يدعمها: تُفعَّل بالبصمة نفسها، وذلك تأكيد كافٍ.
 * undefined: لا بصمة على هذا الجهاز، فالسحب يكفي. كمبيوتر الفرع مشترك، فلا تُفعَّل عليه بصمة موظف تلقائياً.
 */
export async function confirmFingerprint(session: DeviceSession, options: PasskeyOptions, renew = false): Promise<PunchPasskey | undefined> {
  if (!options.available || (!options.enabled && !(isPhoneUi() && (await fingerprintSupported())))) return undefined;
  if (renew || !options.enabled) {
    await enableFingerprint(session).catch(() => { throw new FingerprintError("لم تُؤكَّد البصمة، ولم يُسجَّل شيء. اسحب مرة أخرى."); });
    return undefined;
  }
  const credential = (await navigator.credentials.get({
    publicKey: {
      challenge: fromBase64Url(options.challenge ?? ""),
      rpId: options.rpId,
      allowCredentials: (options.credentials ?? []).map((id) => ({ type: "public-key" as const, id: fromBase64Url(id) })),
      userVerification: "required",
      timeout: 60000,
    },
  }).catch(() => null)) as PublicKeyCredential | null;
  if (!credential) throw new FingerprintError("لم تُؤكَّد البصمة، ولم يُسجَّل شيء. اسحب مرة أخرى.");
  const response = credential.response as AuthenticatorAssertionResponse;
  return {
    challenge: options.challenge ?? "",
    credentialId: toBase64Url(credential.rawId),
    clientDataJSON: toBase64Url(response.clientDataJSON),
    authenticatorData: toBase64Url(response.authenticatorData),
    signature: toBase64Url(response.signature),
  };
}
