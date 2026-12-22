// «العضوية بالبصمة» (18 ديسمبر 2026): طلب البصمة من المتصفح (WebAuthn) وتحويل ردّه إلى نص للخادم.
// المطابق في الخادم: MembershipPasskeys.cs.

/** بطاقة أُنشئت للتو في صفحة التحقق (ترقية عضو قديم): صفحة «بطاقتي» تعرضها بلا بصمة ثانية. */
export const walletOpenedKey = "vellpos-card-opened";

export function toBase64Url(buffer: ArrayBuffer | null | undefined) {
  if (!buffer) return "";
  let text = "";
  for (const byte of new Uint8Array(buffer)) text += String.fromCharCode(byte);
  return btoa(text).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
}

export function fromBase64Url(text: string) {
  const padded = text.replace(/-/g, "+").replace(/_/g, "/").padEnd(Math.ceil(text.length / 4) * 4, "=");
  const raw = atob(padded);
  const bytes = new Uint8Array(raw.length);
  for (let index = 0; index < raw.length; index += 1) bytes[index] = raw.charCodeAt(index);
  return bytes.buffer;
}

/** البصمة تعمل فقط على صفحة آمنة (https) وفي متصفح يدعم مفاتيح المرور. */
export function passkeysSupported() {
  return typeof window !== "undefined" && window.isSecureContext === true && typeof window.PublicKeyCredential === "function"
    && typeof navigator.credentials?.create === "function";
}

interface CreateOptions {
  challenge: string;
  rp: { id: string; name: string };
  user: { id: string; name: string; displayName: string };
  pubKeyCredParams: { type: "public-key"; alg: number }[];
  authenticatorSelection: AuthenticatorSelectionCriteria;
  attestation: AttestationConveyancePreference;
  /** مفاتيح بطاقات المحل: هاتف يحمل أحدها يرد InvalidStateError فتُفتح بطاقته بدل إنشاء ثانية. */
  excludeCredentials?: { type: "public-key"; id: string }[];
  timeout: number;
}

interface GetOptions {
  challenge: string;
  rpId: string;
  userVerification: UserVerificationRequirement;
  timeout: number;
}

/** يسجّل مفتاح بصمة جديداً ويعيد ما يتحقق منه الخادم، أو null إن ألغى الزبون. */
export async function createPasskey(options: CreateOptions) {
  const credential = await navigator.credentials.create({
    publicKey: {
      ...options,
      challenge: fromBase64Url(options.challenge),
      user: { ...options.user, id: fromBase64Url(options.user.id) },
      excludeCredentials: (options.excludeCredentials ?? []).map((item) => ({ type: item.type, id: fromBase64Url(item.id), transports: ["internal" as const] })),
    },
  }) as PublicKeyCredential | null;
  if (!credential) return null;
  const response = credential.response as AuthenticatorAttestationResponse;
  return {
    id: toBase64Url(credential.rawId),
    clientDataJSON: toBase64Url(response.clientDataJSON),
    attestationObject: toBase64Url(response.attestationObject),
  };
}

/** يطلب بصمة صاحب البطاقة (الهاتف يختار مفتاحه بنفسه)، أو null إن ألغى. */
export async function readPasskey(options: GetOptions) {
  const credential = await navigator.credentials.get({
    publicKey: { ...options, challenge: fromBase64Url(options.challenge) },
  }) as PublicKeyCredential | null;
  if (!credential) return null;
  const response = credential.response as AuthenticatorAssertionResponse;
  return {
    id: toBase64Url(credential.rawId),
    clientDataJSON: toBase64Url(response.clientDataJSON),
    authenticatorData: toBase64Url(response.authenticatorData),
    signature: toBase64Url(response.signature),
  };
}
