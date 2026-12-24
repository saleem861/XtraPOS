/** إنشاء مفتاح Passkey واستعماله. الجواب بصيغة base64url كما ينتظره الخادم. */
export function toBytes(value: string): Uint8Array<ArrayBuffer> {
  const text = atob(value.replace(/-/g, "+").replace(/_/g, "/"));
  const bytes = new Uint8Array(text.length);
  for (let index = 0; index < text.length; index += 1) bytes[index] = text.charCodeAt(index);
  return bytes;
}

export function toBase64Url(value: ArrayBuffer): string {
  return btoa(String.fromCharCode(...new Uint8Array(value))).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
}

export const passkeysSupported = () => typeof window !== "undefined" && window.isSecureContext && typeof PublicKeyCredential !== "undefined";

/** securityKey=true يقبل مفتاح أمان خارجياً أيضاً (حساب المالك). */
export async function createPasskey(input: { challenge: string; rpId: string; userId: string; name: string; securityKey?: boolean }) {
  const credential = (await navigator.credentials.create({
    publicKey: {
      challenge: toBytes(input.challenge),
      rp: { name: "VellPOS", id: input.rpId },
      user: { id: toBytes(input.userId), name: input.name, displayName: input.name },
      pubKeyCredParams: [{ type: "public-key", alg: -7 }],
      authenticatorSelection: input.securityKey
        ? { residentKey: "preferred", userVerification: "required" }
        : { residentKey: "required", requireResidentKey: true, userVerification: "required" },
      timeout: 120000,
      attestation: "none",
    },
  })) as PublicKeyCredential | null;
  if (!credential) throw new DOMException("No credential", "NotAllowedError");
  const response = credential.response as AuthenticatorAttestationResponse;
  return {
    challenge: input.challenge,
    id: toBase64Url(credential.rawId),
    clientDataJSON: toBase64Url(response.clientDataJSON),
    attestationObject: toBase64Url(response.attestationObject),
  };
}

export async function askPasskey(input: { challenge: string; rpId: string; credentials?: string[] }) {
  const credential = (await navigator.credentials.get({
    publicKey: {
      challenge: toBytes(input.challenge),
      rpId: input.rpId,
      userVerification: "required",
      timeout: 120000,
      allowCredentials: input.credentials?.map((id) => ({ type: "public-key" as const, id: toBytes(id) })),
    },
  })) as PublicKeyCredential | null;
  if (!credential) throw new DOMException("No credential", "NotAllowedError");
  const response = credential.response as AuthenticatorAssertionResponse;
  return {
    challenge: input.challenge,
    id: toBase64Url(credential.rawId),
    clientDataJSON: toBase64Url(response.clientDataJSON),
    authenticatorData: toBase64Url(response.authenticatorData),
    signature: toBase64Url(response.signature),
  };
}
