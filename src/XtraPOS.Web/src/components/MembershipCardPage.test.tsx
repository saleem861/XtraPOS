import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { MembershipCardPage, passkeyFailure, walletTicketKey } from "./MembershipCardPage";
import { makeOfflinePin, offlineCardKey, offlineCode } from "../membership/offlineCard";

// الكاميرا لا تعمل في بيئة الفحص: «مسح الرمز» يسلّم النص الممسوح مباشرة.
const scanned = { text: "" };
vi.mock("../membership/displayScan", async (original) => ({
  ...(await original<typeof import("../membership/displayScan")>()),
  cameraSupported: () => true,
  startDisplayScan: async (_video: HTMLVideoElement, onText: (text: string) => void) => {
    window.setTimeout(() => onText(scanned.text), 0);
    return () => undefined;
  },
}));

const card = { number: "9944000000000000", spaced: "9944 0000 0000 0000", name: "أحمد خليل", title: "عالم المدخن", subtitle: "بطاقة عضوية", address: null, background: "#1F3A5F", tier: "عضو" };

describe("MembershipCardPage", () => {
  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
    localStorage.clear();
    sessionStorage.clear();
    window.history.replaceState(null, "", "/");
  });

  it("lets a phone with no fingerprint in with one press, asks for no password, and opens the card by itself later", async () => {
    const posts: { url: string; body: Record<string, unknown> }[] = [];
    const opened = { kind: "Counter", delivered: true, ticket: "ticket-1", session: "session-1", code: "9945000000000009", otp: "4712", seconds: 60, passkey: true, card, passwordId: "pw-abc123" };
    const fetchMock = vi.fn(async (url: string, init?: RequestInit) => {
      if (init?.method === "POST") {
        posts.push({ url, body: JSON.parse(String(init.body)) });
        if (url.endsWith("/my-card/code")) return { ok: true, status: 200, json: async () => ({ code: "9945000000000009", otp: "4712", seconds: 60 }) };
        return { ok: true, status: 200, json: async () => opened };
      }
      return { ok: true, status: 200, json: async () => ({ kind: "Counter", shopName: "محل التجربة", customerName: null, hasCard: false }) };
    });
    vi.stubGlobal("fetch", fetchMock);
    const first = render(<MembershipCardPage pathname="/membership/card/counter-token" />);

    const submit = await screen.findByRole("button", { name: "ادخل إلى بطاقتي" });
    // لا بصمة على هذا الهاتف: لا كلمة سر ولا زر بصمة.
    expect(screen.queryByLabelText("كلمة السر")).toBeNull();
    expect(screen.queryByRole("button", { name: /الدخول بالبصمة/ })).toBeNull();
    // دخول مباشر: لا اسم ولا رقم جوال.
    expect(screen.queryByLabelText("الاسم")).toBeNull();
    expect(screen.queryByLabelText("رقم الجوال")).toBeNull();
    fireEvent.click(submit);

    // أول اختبار في الملف: على جهاز النشر البطيء قد يتجاوز التوقيع أول مرة ثانية واحدة.
    await waitFor(() => expect(screen.getByText("أظهر الرمز للبائع")).toBeTruthy(), { timeout: 5000 });
    expect(posts[0].url).toBe("/api/membership/card/counter-token/password");
    const secret = localStorage.getItem("vellpos-card-secret") ?? "";
    expect(secret.length).toBeGreaterThanOrEqual(40);
    expect(secret.length).toBeLessThanOrEqual(64);
    expect(posts[0].body).toEqual({ ticket: "", password: secret });
    expect(screen.getByText("وصلت بطاقتك للبائع الآن.")).toBeTruthy();
    expect(localStorage.getItem("vellpos-card-password")).toBe("pw-abc123");
    expect(localStorage.getItem(walletTicketKey)).toBe("ticket-1");
    first.unmount();

    // الزيارة التالية من الأيقونة المثبتة: تفتح وحدها بما حفظه الهاتف.
    posts.length = 0;
    render(<MembershipCardPage pathname="/membership/card" />);
    await waitFor(() => expect(screen.getByText("أظهر الرمز للبائع")).toBeTruthy(), { timeout: 5000 });
    expect(posts[0]).toEqual({ url: "/api/membership/my-card/password", body: { id: "pw-abc123", password: secret } });
  });

  it("asks a customer who chose a password earlier for it once, then remembers it on the phone", async () => {
    localStorage.setItem("vellpos-card-password", "pw-abc123");
    const posts: { url: string; body: Record<string, unknown> }[] = [];
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      const body = JSON.parse(String(init?.body ?? "{}")) as Record<string, unknown>;
      posts.push({ url, body });
      if (body.password === "0000") return { ok: true, status: 200, json: async () => ({ session: "session-1", code: "9945000000000009", otp: "4712", seconds: 60, passkey: true, card, passwordId: "pw-abc123" }) };
      return { ok: false, status: 409, json: async () => ({ code: "MEMBERSHIP_PASSWORD_WRONG", message: "كلمة السر غير صحيحة." }) };
    }));
    const first = render(<MembershipCardPage pathname="/membership/card" />);
    fireEvent.change(await screen.findByLabelText("كلمة السر"), { target: { value: "1111" } });
    fireEvent.click(screen.getByRole("button", { name: "افتح بطاقتي" }));
    expect(await screen.findByText("كلمة السر غير صحيحة.")).toBeTruthy();
    expect(localStorage.getItem("vellpos-card-secret")).toBeNull();
    fireEvent.change(screen.getByLabelText("كلمة السر"), { target: { value: "0000" } });
    fireEvent.click(screen.getByRole("button", { name: "افتح بطاقتي" }));
    await waitFor(() => expect(screen.getByText("أظهر الرمز للبائع")).toBeTruthy(), { timeout: 5000 });
    first.unmount();
    posts.length = 0;
    render(<MembershipCardPage pathname="/membership/card" />);
    await waitFor(() => expect(screen.getByText("أظهر الرمز للبائع")).toBeTruthy(), { timeout: 5000 });
    expect(posts[0]).toEqual({ url: "/api/membership/my-card/password", body: { id: "pw-abc123", password: "0000" } });
  });

  it("asks for nothing when the cashier chose the customer", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => ({ ok: true, status: 200, json: async () => ({ kind: "Enrollment", customerName: "أحمد خليل", hasCard: false, card: { ...card, tier: "ذهبي" } }) })));
    render(<MembershipCardPage pathname="/membership/card/enroll-token" />);
    expect(await screen.findByRole("button", { name: "ادخل إلى بطاقتي" })).toBeTruthy();
    expect(screen.queryByLabelText("الاسم")).toBeNull();
    expect(screen.queryByLabelText("كلمة السر")).toBeNull();
    expect(screen.getByText("ذهبي")).toBeTruthy();
  });

  it("goes in without a password when the phone supports passkeys but has no fingerprint or screen lock", async () => {
    vi.stubGlobal("isSecureContext", true);
    vi.stubGlobal("PublicKeyCredential", Object.assign(function PublicKeyCredential() { /* متصفح يدعم مفاتيح المرور */ }, { isUserVerifyingPlatformAuthenticatorAvailable: async () => false }));
    vi.stubGlobal("navigator", { ...navigator, userAgent: "Android", credentials: { create: vi.fn(), get: vi.fn() } });
    vi.stubGlobal("fetch", vi.fn(async () => ({ ok: true, status: 200, json: async () => ({ kind: "Counter", shopName: "محل التجربة", customerName: null, hasCard: false }) })));
    render(<MembershipCardPage pathname="/membership/card/counter-token" />);
    expect(await screen.findByRole("button", { name: "ادخل إلى بطاقتي" })).toBeTruthy();
    expect(screen.queryByLabelText("كلمة السر")).toBeNull();
  });

  it("lets the customer in without a fingerprint that did not complete, and go back to it", async () => {
    vi.stubGlobal("isSecureContext", true);
    vi.stubGlobal("PublicKeyCredential", Object.assign(function PublicKeyCredential() { /* متصفح يدعم البصمة */ }, { isUserVerifyingPlatformAuthenticatorAvailable: async () => true }));
    const create = vi.fn(async () => { throw Object.assign(new Error("refused"), { name: "NotAllowedError" }); });
    vi.stubGlobal("navigator", { ...navigator, userAgent: "Android", credentials: { create, get: vi.fn() } });
    vi.stubGlobal("fetch", vi.fn(async (url: string) => {
      if (String(url).endsWith("/passkey/options")) return { ok: true, status: 200, json: async () => ({ state: "state-1", publicKey: { challenge: "Y2hhbGxlbmdl", rp: { id: "localhost", name: "عالم المدخن" }, user: { id: "OTk0NA", name: "يحيى", displayName: "يحيى" }, pubKeyCredParams: [], authenticatorSelection: {}, attestation: "none", timeout: 1000 } }) };
      return { ok: true, status: 200, json: async () => ({ kind: "Counter", customerName: "يحيى خضر", hasCard: false, card }) };
    }));
    render(<MembershipCardPage pathname="/membership/card/counter-token" />);
    fireEvent.click(await screen.findByRole("button", { name: "ادخل إلى بطاقتي" }));
    expect(await screen.findByText(/لم تكتمل البصمة على هذا الهاتف/)).toBeTruthy();
    expect(screen.queryByLabelText("كلمة السر")).toBeNull();
    fireEvent.click(screen.getByRole("button", { name: "الدخول بالبصمة" }));
    expect(screen.getByRole("button", { name: "ادخل إلى بطاقتي" })).toBeTruthy();
    expect(screen.getByRole("button", { name: "البصمة لا تعمل؟ ادخل بدونها" })).toBeTruthy();
  });

  it("activates the card with a fingerprint and shows a changing code and the install button", async () => {
    vi.stubGlobal("isSecureContext", true);
    vi.stubGlobal("PublicKeyCredential", function PublicKeyCredential() { /* متصفح يدعم البصمة */ });
    const bytes = (text: string) => new TextEncoder().encode(text).buffer;
    const create = vi.fn(async () => ({ rawId: bytes("cred"), response: { clientDataJSON: bytes("client"), attestationObject: bytes("attestation") } }));
    vi.stubGlobal("navigator", { ...navigator, userAgent: "Android", credentials: { create, get: vi.fn() } });
    const posts: { url: string; body: Record<string, unknown> }[] = [];
    const fetchMock = vi.fn(async (url: string, init?: RequestInit) => {
      if (init?.method !== "POST") return { ok: true, status: 200, json: async () => ({ kind: "Counter", customerName: "يحيى خضر", card: { ...card, number: "", name: "يحيى خضر", tier: "ذهبي" } }) };
      posts.push({ url, body: JSON.parse(String(init.body)) });
      if (url.endsWith("/passkey/options")) {
        return { ok: true, status: 200, json: async () => ({ state: "state-1", publicKey: { challenge: "Y2hhbGxlbmdl", rp: { id: "localhost", name: "عالم المدخن" }, user: { id: "OTk0NA", name: "يحيى خضر", displayName: "يحيى خضر" }, pubKeyCredParams: [{ type: "public-key", alg: -7 }], authenticatorSelection: {}, attestation: "none", timeout: 1000 } }) };
      }
      return { ok: true, status: 200, json: async () => ({ kind: "Counter", delivered: true, ticket: "ticket-p", session: "session-1", code: "9945000000000009", otp: "4712", seconds: 60, passkey: true, card: { ...card, name: "يحيى خضر", tier: "ذهبي" } }) };
    });
    vi.stubGlobal("fetch", fetchMock);
    render(<MembershipCardPage pathname="/membership/card/counter-token" />);

    // الاسم كما في شاشة البيع: لا يُسأل الزبون عن شيء، يلمس البصمة فقط.
    const activate = await screen.findByRole("button", { name: "ادخل إلى بطاقتي" });
    expect(screen.queryByLabelText("الاسم")).toBeNull();
    expect(screen.getByText("يحيى خضر")).toBeTruthy();
    fireEvent.click(activate);

    await waitFor(() => expect(screen.getByText("أظهر الرمز للبائع")).toBeTruthy());
    expect(create).toHaveBeenCalledTimes(1);
    expect(posts[1].url).toBe("/api/membership/card/counter-token/passkey");
    expect(posts[1].body).toMatchObject({ state: "state-1", id: "Y3JlZA", clientDataJSON: "Y2xpZW50", attestationObject: "YXR0ZXN0YXRpb24" });
    expect(await screen.findByRole("img", { name: "رمز العضوية" })).toBeTruthy();
    expect(screen.getByRole("button", { name: "تثبيت العضوية على الشاشة الرئيسية" })).toBeTruthy();
    // بلا قارئ صوري: الخانات الأربع تحت الرمز يكتبها البائع في «إدخال OTP».
    expect(screen.getByLabelText("رقم الإدخال 4712")).toBeTruthy();
    expect(screen.getByText("وصلت بطاقتك للبائع الآن.")).toBeTruthy();
    expect(window.location.pathname).toBe("/membership/card");
    // قارئ لا يقرأ QR: الرمز نفسه كباركود.
    fireEvent.click(screen.getByRole("button", { name: /أظهر باركود/ }));
    expect(screen.getByRole("img", { name: "باركود العضوية 9945000000000009" })).toBeTruthy();
  });

  it("lets an unknown customer in with one press and hides the empty name on the card", async () => {
    vi.stubGlobal("isSecureContext", true);
    vi.stubGlobal("PublicKeyCredential", function PublicKeyCredential() { /* متصفح يدعم البصمة */ });
    const bytes = (text: string) => new TextEncoder().encode(text).buffer;
    const create = vi.fn(async () => ({ rawId: bytes("cred"), response: { clientDataJSON: bytes("client"), attestationObject: bytes("attestation") } }));
    vi.stubGlobal("navigator", { ...navigator, userAgent: "iPhone", credentials: { create, get: vi.fn() } });
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      if (init?.method !== "POST") return { ok: true, status: 200, json: async () => ({ kind: "Counter", shopName: "محل التجربة", customerName: null, hasCard: false }) };
      if (url.endsWith("/passkey/options")) return { ok: true, status: 200, json: async () => ({ state: "state-1", publicKey: { challenge: "Y2hhbGxlbmdl", rp: { id: "localhost", name: "عالم المدخن" }, user: { id: "OTk0NA", name: "عالم المدخن", displayName: "عالم المدخن" }, pubKeyCredParams: [], authenticatorSelection: {}, attestation: "none", timeout: 1000 } }) };
      return { ok: true, status: 200, json: async () => ({ kind: "Counter", delivered: true, session: "session-1", code: "9945000000000009", seconds: 60, passkey: true, card: { ...card, name: "عضو" } }) };
    }));
    const { container } = render(<MembershipCardPage pathname="/membership/card/counter-token" />);
    const enter = await screen.findByRole("button", { name: "ادخل إلى بطاقتي" });
    expect(container.querySelectorAll("input")).toHaveLength(0);
    fireEvent.click(enter);
    await waitFor(() => expect(screen.getByText("وصلت بطاقتك للبائع الآن.")).toBeTruthy());
    expect(create).toHaveBeenCalledTimes(1);
    expect(container.querySelector(".mc-member")).toBeNull();
  });

  it("opens a returning customer's own card when the page kept nothing but the phone still has its passkey (iPhone)", async () => {
    vi.stubGlobal("isSecureContext", true);
    vi.stubGlobal("PublicKeyCredential", function PublicKeyCredential() { /* متصفح يدعم البصمة */ });
    const bytes = (text: string) => new TextEncoder().encode(text).buffer;
    const create = vi.fn(async () => { throw Object.assign(new Error("excluded"), { name: "InvalidStateError" }); });
    const get = vi.fn(async () => ({ rawId: bytes("cred"), response: { clientDataJSON: bytes("client"), authenticatorData: bytes("auth"), signature: bytes("sig") } }));
    vi.stubGlobal("navigator", { ...navigator, userAgent: "iPhone", credentials: { create, get } });
    const posts: string[] = [];
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      if (init?.method !== "POST") return { ok: true, status: 200, json: async () => ({ kind: "Counter", shopName: "محل التجربة", customerName: null, hasCard: false }) };
      posts.push(url);
      if (url.endsWith("/passkey/options")) return { ok: true, status: 200, json: async () => ({ state: "state-1", publicKey: { challenge: "Y2hhbGxlbmdl", rp: { id: "localhost", name: "عالم المدخن" }, user: { id: "OTk0NA", name: "x", displayName: "x" }, pubKeyCredParams: [], authenticatorSelection: {}, attestation: "none", timeout: 1000, excludeCredentials: [{ type: "public-key", id: "Y3JlZA" }] } }) };
      if (url.endsWith("/my-card/options")) return { ok: true, status: 200, json: async () => ({ state: "state-2", publicKey: { challenge: "Y2hhbGxlbmdl", rpId: "localhost", userVerification: "required", timeout: 1000 } }) };
      return { ok: true, status: 200, json: async () => ({ kind: "Counter", delivered: true, session: "session-2", code: "9945000000000009", seconds: 60, passkey: true, card }) };
    }));
    render(<MembershipCardPage pathname="/membership/card/counter-token" />);
    fireEvent.click(await screen.findByRole("button", { name: "ادخل إلى بطاقتي" }));
    await waitFor(() => expect(screen.getByText("وصلت بطاقتك للبائع الآن.")).toBeTruthy());
    expect(screen.getByText("أحمد خليل")).toBeTruthy();
    const asked = (create.mock.calls[0] as unknown as [{ publicKey: { excludeCredentials: { id: ArrayBuffer }[] } }])[0].publicKey;
    expect(new TextDecoder().decode(asked.excludeCredentials[0].id)).toBe("cred");
    // لا بطاقة ثانية.
    expect(posts.some((url) => url.endsWith("/card/counter-token/passkey"))).toBe(false);
    expect(posts.some((url) => url.endsWith("/my-card/open"))).toBe(true);
  });

  it("opens the installed card with the owner's fingerprint only", async () => {
    vi.stubGlobal("isSecureContext", true);
    vi.stubGlobal("PublicKeyCredential", function PublicKeyCredential() { /* متصفح يدعم البصمة */ });
    const bytes = (text: string) => new TextEncoder().encode(text).buffer;
    const get = vi.fn(async () => ({ rawId: bytes("cred"), response: { clientDataJSON: bytes("client"), authenticatorData: bytes("auth"), signature: bytes("sig") } }));
    vi.stubGlobal("navigator", { ...navigator, userAgent: "Android", credentials: { create: vi.fn(), get } });
    const fetchMock = vi.fn(async (url: string) => {
      if (url.endsWith("/my-card/options")) return { ok: true, status: 200, json: async () => ({ state: "state-2", publicKey: { challenge: "Y2hhbGxlbmdl", rpId: "localhost", userVerification: "required", timeout: 1000 } }) };
      return { ok: true, status: 200, json: async () => ({ ticket: "ticket-o", session: "session-2", code: "9945000000000009", seconds: 60, passkey: true, card }) };
    });
    vi.stubGlobal("fetch", fetchMock);
    render(<MembershipCardPage pathname="/membership/card" />);

    await waitFor(() => expect(screen.getByText("أظهر الرمز للبائع")).toBeTruthy());
    expect(get).toHaveBeenCalledTimes(1);
    expect(screen.getByText("أحمد خليل")).toBeTruthy();
    expect(screen.getByText(/صالح دقيقة واحدة ولمسح واحد/)).toBeTruthy();
  });

  it("makes the same offline code as the server for a card key (MembershipPasskeyTests vector)", async () => {
    // مفتاح الشركة 1..32، البطاقة 9944123456789015، الوقت 19 ديسمبر 2026 10:00 UTC.
    const code = await offlineCode("9944123456789015", "urPAM1m0sDqSlqlUiDAta9X_fpnaJmYpDWTbTGsDdcg", Date.UTC(2026, 11, 19, 10, 0, 0));
    expect(code).toBe("9947030448800123456789018960231408");
    expect(await offlineCode("7290001234567", "urPAM1m0sDqSlqlUiDAta9X_fpnaJmYpDWTbTGsDdcg", Date.now())).toBe("");
  });

  it("keeps the card on the phone and opens it by fingerprint with no internet, without the short number", async () => {
    vi.stubGlobal("isSecureContext", true);
    vi.stubGlobal("PublicKeyCredential", function PublicKeyCredential() { /* متصفح يدعم البصمة */ });
    const bytes = (text: string) => new TextEncoder().encode(text).buffer;
    const verified = new Uint8Array(37);
    verified[32] = 0x05;
    const get = vi.fn(async () => ({ rawId: bytes("cred"), response: { clientDataJSON: bytes("client"), authenticatorData: verified.buffer, signature: bytes("sig") } }));
    vi.stubGlobal("navigator", { ...navigator, userAgent: "Android", credentials: { create: vi.fn(), get } });
    const own = { ...card, number: "9944123456789015" };
    vi.stubGlobal("fetch", vi.fn(async (url: string) => {
      if (url.endsWith("/my-card/options")) return { ok: true, status: 200, json: async () => ({ state: "state-2", publicKey: { challenge: "Y2hhbGxlbmdl", rpId: "localhost", userVerification: "required", timeout: 1000 } }) };
      return { ok: true, status: 200, json: async () => ({ session: "session-2", code: "9945000000000009", otp: "4821", seconds: 60, passkey: true, card: own, offlineKey: "urPAM1m0sDqSlqlUiDAta9X_fpnaJmYpDWTbTGsDdcg" }) };
    }));
    const first = render(<MembershipCardPage pathname="/membership/card" />);
    await waitFor(() => expect(screen.getByText("أظهر الرمز للبائع")).toBeTruthy());
    const saved = JSON.parse(localStorage.getItem(offlineCardKey)!);
    expect(saved.key).toBe("urPAM1m0sDqSlqlUiDAta9X_fpnaJmYpDWTbTGsDdcg");
    expect(saved.card.number).toBe("9944123456789015");
    expect(saved.credential).toBe("Y3JlZA");
    first.unmount();

    // الزيارة التالية: لا إنترنت. البصمة يتحقق منها الهاتف، والرمز يولّده بنفسه.
    get.mockClear();
    vi.stubGlobal("fetch", vi.fn(async () => { throw new TypeError("Failed to fetch"); }));
    render(<MembershipCardPage pathname="/membership/card" />);
    await waitFor(() => expect(screen.getByText(/بطاقتك تعمل بلا إنترنت/)).toBeTruthy());
    expect(get).toHaveBeenCalledTimes(1);
    const asked = (get.mock.calls[0] as unknown as [{ publicKey: { allowCredentials: { id: ArrayBuffer }[]; userVerification: string } }])[0].publicKey;
    expect(asked.userVerification).toBe("required");
    expect(new TextDecoder().decode(asked.allowCredentials[0].id)).toBe("cred");
    expect(screen.getByText("أحمد خليل")).toBeTruthy();
    expect(screen.getByText(/الرقم القصير متوقف/)).toBeTruthy();
    expect(screen.queryByText(/أو أعطِ البائع هذا الرقم/)).toBeNull();
  });

  it("does not open the saved card offline when the fingerprint was not verified", async () => {
    vi.stubGlobal("isSecureContext", true);
    vi.stubGlobal("PublicKeyCredential", function PublicKeyCredential() { /* متصفح يدعم البصمة */ });
    localStorage.setItem(offlineCardKey, JSON.stringify({ key: "urPAM1m0sDqSlqlUiDAta9X_fpnaJmYpDWTbTGsDdcg", card: { ...card, number: "9944123456789015" } }));
    const get = vi.fn(async () => { throw new DOMException("cancelled", "NotAllowedError"); });
    vi.stubGlobal("navigator", { ...navigator, userAgent: "Android", credentials: { create: vi.fn(), get } });
    vi.stubGlobal("fetch", vi.fn(async () => { throw new TypeError("Failed to fetch"); }));
    render(<MembershipCardPage pathname="/membership/card" />);
    await waitFor(() => expect(get).toHaveBeenCalledTimes(1));
    fireEvent.click(screen.getByRole("button", { name: "افتح بطاقتي بالبصمة" }));
    await waitFor(() => expect(screen.getByText(/لم تكتمل البصمة/)).toBeTruthy());
    expect(screen.queryByText(/بطاقتك تعمل بلا إنترنت/)).toBeNull();
  });

  it("asks for the internet to reactivate the card when nothing is saved on the phone (browsing data cleared)", async () => {
    vi.stubGlobal("isSecureContext", true);
    vi.stubGlobal("PublicKeyCredential", function PublicKeyCredential() { /* متصفح يدعم البصمة */ });
    const get = vi.fn();
    vi.stubGlobal("navigator", { ...navigator, userAgent: "Android", credentials: { create: vi.fn(), get } });
    vi.stubGlobal("fetch", vi.fn(async () => { throw new TypeError("Failed to fetch"); }));
    render(<MembershipCardPage pathname="/membership/card" />);
    await waitFor(() => expect(screen.getByText(/يجب الاتصال بالإنترنت لإعادة تفعيل بطاقة عضويتك/)).toBeTruthy());
    expect(get).not.toHaveBeenCalled();
  });

  it("tells an employee whose phone has the app that the card is in the app, and offers the way back when opened from it", async () => {
    vi.stubGlobal("isSecureContext", true);
    vi.stubGlobal("PublicKeyCredential", function PublicKeyCredential() { /* متصفح يدعم البصمة */ });
    const bytes = (text: string) => new TextEncoder().encode(text).buffer;
    const get = vi.fn(async () => ({ rawId: bytes("cred"), response: { clientDataJSON: bytes("client"), authenticatorData: bytes("auth"), signature: bytes("sig") } }));
    vi.stubGlobal("navigator", { ...navigator, userAgent: "Android", credentials: { create: vi.fn(), get } });
    vi.stubGlobal("fetch", vi.fn(async (url: string) => {
      if (url.endsWith("/my-card/options")) return { ok: true, status: 200, json: async () => ({ state: "state-2", publicKey: { challenge: "Y2hhbGxlbmdl", rpId: "localhost", userVerification: "required", timeout: 1000 } }) };
      return { ok: true, status: 200, json: async () => ({ session: "session-2", code: "9945000000000009", seconds: 60, passkey: true, card }) };
    }));
    // هاتف موظف مربوط بالتطبيق، فتح البطاقة من المتصفح بعد مسح رمز المحل.
    localStorage.setItem("xtrapos.centralHost.device", "{}");
    const first = render(<MembershipCardPage pathname="/membership/card" />);
    await waitFor(() => expect(screen.getByText(/تم تثبيت بطاقة العضوية في تطبيقك/)).toBeTruthy());
    expect(screen.queryByRole("button", { name: "تثبيت العضوية على الشاشة الرئيسية" })).toBeNull();
    expect(screen.queryByRole("button", { name: "العودة إلى التطبيق" })).toBeNull();
    first.unmount();

    // من بطاقة «العضوية» في التطبيق: زر العودة، بلا رسالة التثبيت.
    window.history.replaceState(null, "", "/membership/card?app=1");
    render(<MembershipCardPage pathname="/membership/card" />);
    await waitFor(() => expect(screen.getByText("أظهر الرمز للبائع")).toBeTruthy());
    expect(screen.getByRole("button", { name: "العودة إلى التطبيق" })).toBeTruthy();
    expect(screen.queryByText(/تم تثبيت بطاقة العضوية في تطبيقك/)).toBeNull();
    expect(screen.queryByRole("button", { name: "تثبيت العضوية على الشاشة الرئيسية" })).toBeNull();
  });

  it("shows a card just made by an old member without a second fingerprint, with the shop icon and a signed code", async () => {
    vi.stubGlobal("isSecureContext", true);
    vi.stubGlobal("PublicKeyCredential", function PublicKeyCredential() { /* متصفح يدعم البصمة */ });
    const get = vi.fn();
    vi.stubGlobal("navigator", { ...navigator, userAgent: "Android", credentials: { create: vi.fn(), get } });
    vi.stubGlobal("fetch", vi.fn());
    const manifest = document.createElement("link");
    manifest.rel = "manifest";
    manifest.href = "/manifest.webmanifest";
    document.head.append(manifest);
    const signed = "9946" + "030412345" + "12345678901" + "0123456789";
    sessionStorage.setItem("vellpos-card-opened", JSON.stringify({ ticket: "ticket-u", session: "session-u", code: signed, otp: "5521", seconds: 60, passkey: true, card, business: "11111111-1111-1111-1111-111111111111", icon: "0123456789abcdef" }));
    render(<MembershipCardPage pathname="/membership/card" />);

    await waitFor(() => expect(screen.getByText("أظهر الرمز للبائع")).toBeTruthy());
    expect(get).not.toHaveBeenCalled();
    expect(sessionStorage.getItem("vellpos-card-opened")).toBeNull();
    expect(localStorage.getItem(walletTicketKey)).toBe("ticket-u");
    expect(screen.getByLabelText("رقم الإدخال 5521")).toBeTruthy();
    // الرمز الموقّع أطول من باركود يُقرأ على هاتف: QR والخانات الأربع فقط.
    expect(screen.queryByRole("button", { name: /أظهر باركود/ })).toBeNull();
    // أيقونة الشاشة الرئيسية من أيقونة الشركة المرفوعة.
    expect(manifest.getAttribute("href")).toContain("business=11111111-1111-1111-1111-111111111111&v=0123456789abcdef");
    manifest.remove();
  });

  it("refuses a second card from a code already used for this customer", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => ({ ok: true, json: async () => ({ kind: "Used", customerName: "يحيى خضر" }) })));
    render(<MembershipCardPage pathname="/membership/card/counter-token" />);
    await waitFor(() => expect(screen.getByText(/اطلب من البائع إدخال رقمك من جديد/)).toBeTruthy());
  });

  it("explains an unknown or expired code", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => ({ ok: true, json: async () => ({ kind: "Expired" }) })));
    render(<MembershipCardPage pathname="/membership/card/old-token" />);
    await waitFor(() => expect(screen.getByText("انتهت صلاحية الرمز. اطلب من البائع رمزاً جديداً.")).toBeTruthy());
  });

  it("tells the customer to scan the code now on the shop screen when the link is an old one", async () => {
    window.history.replaceState(null, "", "/membership/card/counter-token?s=0a1b2c3d4e");
    const fetchMock = vi.fn(async () => ({ ok: true, json: async () => ({ kind: "Expired", stale: true }) }));
    vi.stubGlobal("fetch", fetchMock);
    render(<MembershipCardPage pathname="/membership/card/counter-token" />);
    await waitFor(() => expect(screen.getByText(/امسح الرمز الظاهر الآن على الشاشة/)).toBeTruthy());
    expect(String((fetchMock.mock.calls[0] as unknown as [string])[0])).toContain("s=0a1b2c3d4e");
  });

  it("opens a returning member's own card from the shop screen code and sends it to that till", async () => {
    vi.stubGlobal("isSecureContext", true);
    vi.stubGlobal("PublicKeyCredential", function PublicKeyCredential() { /* متصفح يدعم البصمة */ });
    const bytes = (text: string) => new TextEncoder().encode(text).buffer;
    const get = vi.fn(async () => ({ rawId: bytes("cred"), response: { clientDataJSON: bytes("client"), authenticatorData: bytes("auth"), signature: bytes("sig") } }));
    const create = vi.fn();
    vi.stubGlobal("navigator", { ...navigator, userAgent: "Android", credentials: { create, get } });
    localStorage.setItem(offlineCardKey, JSON.stringify({ key: "urPAM1m0sDqSlqlUiDAta9X_fpnaJmYpDWTbTGsDdcg", card, business: null, icon: null, credential: "Y3JlZA" }));
    window.history.replaceState(null, "", "/membership/card/counter-token?s=0a1b2c3d4e");
    const posts: { url: string; body: Record<string, unknown> }[] = [];
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      if (init?.method === "POST") posts.push({ url, body: JSON.parse(String(init.body)) });
      if (url.endsWith("/my-card/options")) return { ok: true, status: 200, json: async () => ({ state: "state-2", publicKey: { challenge: "Y2hhbGxlbmdl", rpId: "localhost", userVerification: "required", timeout: 1000 } }) };
      if (url.endsWith("/my-card/open")) return { ok: true, status: 200, json: async () => ({ kind: "Counter", delivered: true, ticket: "ticket-o", session: "session-2", code: "9945000000000009", seconds: 60, passkey: true, card }) };
      return { ok: true, status: 200, json: async () => ({ kind: "Counter", shopName: "محل التجربة", customerName: null, hasCard: false }) };
    }));
    render(<MembershipCardPage pathname="/membership/card/counter-token" />);

    await waitFor(() => expect(screen.getByText("وصلت بطاقتك للبائع الآن.")).toBeTruthy());
    // بطاقته نفسها بالبصمة: لا تسجيل جديد، والرمز وختمه يذهبان مع البصمة.
    expect(create).not.toHaveBeenCalled();
    const open = posts.find((post) => post.url.endsWith("/my-card/open"))!;
    expect(open.body.token).toBe("counter-token");
    expect(open.body.stamp).toBe("0a1b2c3d4e");
    expect(window.location.pathname).toBe("/membership/card");
  });

  it("scans the shop screen from the opened card and reaches the till without a second fingerprint", async () => {
    vi.stubGlobal("isSecureContext", true);
    vi.stubGlobal("PublicKeyCredential", function PublicKeyCredential() { /* متصفح يدعم البصمة */ });
    const bytes = (text: string) => new TextEncoder().encode(text).buffer;
    const get = vi.fn(async () => ({ rawId: bytes("cred"), response: { clientDataJSON: bytes("client"), authenticatorData: bytes("auth"), signature: bytes("sig") } }));
    vi.stubGlobal("navigator", { ...navigator, userAgent: "iPhone", credentials: { create: vi.fn(), get } });
    const delivers: Record<string, unknown>[] = [];
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      if (url.endsWith("/my-card/options")) return { ok: true, status: 200, json: async () => ({ state: "state-2", publicKey: { challenge: "Y2hhbGxlbmdl", rpId: "localhost", userVerification: "required", timeout: 1000 } }) };
      if (url.endsWith("/my-card/deliver")) {
        delivers.push(JSON.parse(String(init?.body)));
        return { ok: true, status: 200, json: async () => ({ delivered: true }) };
      }
      return { ok: true, status: 200, json: async () => ({ session: "session-2", code: "9945000000000009", seconds: 60, passkey: true, card }) };
    }));
    scanned.text = "https://app.example.com/membership/card/till-token-1?s=0a1b2c3d4e";
    render(<MembershipCardPage pathname="/membership/card" />);

    fireEvent.click(await screen.findByRole("button", { name: "مسح رمز شاشة المحل" }));
    await waitFor(() => expect(screen.getByText("وصلت بطاقتك للبائع ✓")).toBeTruthy());
    expect(delivers).toEqual([{ session: "session-2", token: "till-token-1", stamp: "0a1b2c3d4e" }]);
    expect(get).toHaveBeenCalledTimes(1);
    expect(screen.queryByRole("dialog", { name: "مسح رمز شاشة المحل" })).toBeNull();
  });

  it("makes a card for the customer being added even on a phone that already has a card (registration code)", async () => {
    vi.stubGlobal("isSecureContext", true);
    vi.stubGlobal("PublicKeyCredential", function PublicKeyCredential() { /* متصفح يدعم البصمة */ });
    const get = vi.fn();
    vi.stubGlobal("navigator", { ...navigator, userAgent: "Android", credentials: { create: vi.fn(), get } });
    localStorage.setItem(offlineCardKey, JSON.stringify({ key: "urPAM1m0sDqSlqlUiDAta9X_fpnaJmYpDWTbTGsDdcg", card, business: null, icon: null, credential: "Y3JlZA" }));
    vi.stubGlobal("fetch", vi.fn(async () => ({ ok: true, status: 200, json: async () => ({ kind: "Enrollment", customerName: "يحيى خضر", card: { ...card, name: "يحيى خضر" } }) })));
    // الرمز القديم لصفحة اختيار الحساب يفتح صفحة البطاقة نفسها.
    render(<MembershipCardPage pathname="/membership/enroll/enroll-token-1" />);
    expect(await screen.findByRole("button", { name: "ادخل إلى بطاقتي" })).toBeTruthy();
    expect(get).not.toHaveBeenCalled();
  });

  it("tells the customer what to fix when the phone refuses the fingerprint, and leaves the reason in the site log", () => {
    const fetchMock = vi.fn(async () => ({ ok: true, json: async () => ({}) }));
    vi.stubGlobal("fetch", fetchMock);
    const refused = Object.assign(new Error("not allowed"), { name: "NotAllowedError" });
    expect(passkeyFailure(refused, "create")).toMatch(/قفل الشاشة بالبصمة/);
    expect((fetchMock.mock.calls[0] as unknown as [string])[0]).toBe("/api/membership/config?passkey=create-NotAllowedError");
    expect(passkeyFailure(Object.assign(new Error("exists"), { name: "InvalidStateError" }), "create")).toMatch(/عندي بطاقة من قبل/);
    expect(passkeyFailure(null, "open")).toBe("لم تكتمل البصمة. اضغط الزر وحاول مرة أخرى.");
  });

  it("opens a password card with no internet only with the right password", async () => {
    const pin = await makeOfflinePin("2468");
    expect(pin).not.toBeNull();
    localStorage.setItem("vellpos-card-password", "pw-abc123");
    localStorage.setItem(offlineCardKey, JSON.stringify({ key: "urPAM1m0sDqSlqlUiDAta9X_fpnaJmYpDWTbTGsDdcg", card: { ...card, number: "9944123456789015" }, business: null, icon: null, credential: null, pin }));
    expect(localStorage.getItem(offlineCardKey)).not.toContain("2468");
    vi.stubGlobal("fetch", vi.fn(async () => { throw new TypeError("Failed to fetch"); }));
    render(<MembershipCardPage pathname="/membership/card" />);
    fireEvent.change(await screen.findByLabelText("كلمة السر"), { target: { value: "1111" } });
    fireEvent.click(screen.getByRole("button", { name: "افتح بطاقتي" }));
    expect(await screen.findByText("كلمة السر غير صحيحة.")).toBeTruthy();
    fireEvent.change(screen.getByLabelText("كلمة السر"), { target: { value: "2468" } });
    fireEvent.click(screen.getByRole("button", { name: "افتح بطاقتي" }));
    await waitFor(() => expect(screen.getByText(/بطاقتك تعمل بلا إنترنت/)).toBeTruthy());
  });
});
