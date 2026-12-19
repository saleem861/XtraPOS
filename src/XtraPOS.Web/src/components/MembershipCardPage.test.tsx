import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { MembershipCardPage, walletTicketKey } from "./MembershipCardPage";

const card = { number: "9944000000000000", spaced: "9944 0000 0000 0000", name: "أحمد خليل", title: "عالم المدخن", subtitle: "بطاقة عضوية", address: null, background: "#1F3A5F", tier: "عضو" };

describe("MembershipCardPage", () => {
  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
    localStorage.clear();
    sessionStorage.clear();
    window.history.replaceState(null, "", "/");
  });

  it("asks a new customer for a name, then shows the card with a barcode (no fingerprint on this phone)", async () => {
    const fetchMock = vi.fn(async (_url: string, init?: RequestInit) => {
      if (init?.method === "POST") {
        expect(JSON.parse(String(init.body))).toEqual({ name: "أحمد خليل", phone: "0599123456" });
        return { ok: true, json: async () => ({ kind: "Counter", delivered: true, ticket: "ticket-1", googleUrl: "https://pay.google.com/gp/v/save/jwt", appleUrl: null, card }) };
      }
      return { ok: true, json: async () => ({ kind: "Counter", shopName: "محل التجربة", customerName: null, hasCard: false, google: true, apple: false }) };
    });
    vi.stubGlobal("fetch", fetchMock);
    render(<MembershipCardPage pathname="/membership/card/counter-token" />);

    const submit = await screen.findByRole("button", { name: "أنشئ بطاقتي" });
    expect((submit as HTMLButtonElement).disabled).toBe(true);
    fireEvent.change(screen.getByLabelText("الاسم"), { target: { value: "أحمد خليل" } });
    fireEvent.change(screen.getByLabelText("رقم الجوال"), { target: { value: "0599123456" } });
    fireEvent.click(submit);

    await waitFor(() => expect(screen.getByText("بطاقتك جاهزة")).toBeTruthy());
    expect(fetchMock.mock.calls[0][0]).toBe("/api/membership/card/counter-token");
    expect(screen.getByText("عالم المدخن")).toBeTruthy();
    expect(screen.getByText("أحمد خليل")).toBeTruthy();
    expect(screen.getByRole("img", { name: "باركود العضوية 9944000000000000" })).toBeTruthy();
    expect(screen.getByText("9944 0000 0000 0000")).toBeTruthy();
    // بطاقات المحفظة أُلغيت (قرار المالك 18 ديسمبر 2026): لا زر محفظة حتى لو أعاد الخادم رابطاً.
    expect(screen.queryByRole("link", { name: /Wallet/ })).toBeNull();
    expect(screen.getByText("وصلت بطاقتك للبائع الآن.")).toBeTruthy();
    expect(localStorage.getItem(walletTicketKey)).toBe("ticket-1");
  });

  it("shows the card at once for a customer the cashier chose, with no questions", async () => {
    const fetchMock = vi.fn(async (_url: string, init?: RequestInit) => {
      if (init?.method === "POST") {
        expect(JSON.parse(String(init.body))).toEqual({});
        return { ok: true, json: async () => ({ kind: "Enrollment", delivered: true, ticket: "ticket-2", googleUrl: null, appleUrl: null, card: { ...card, tier: "ذهبي" } }) };
      }
      return { ok: true, json: async () => ({ kind: "Enrollment", customerName: "أحمد خليل", hasCard: false }) };
    });
    vi.stubGlobal("fetch", fetchMock);
    render(<MembershipCardPage pathname="/membership/card/enroll-token" />);

    await waitFor(() => expect(screen.getByText("بطاقتك جاهزة")).toBeTruthy());
    expect(screen.queryByLabelText("الاسم")).toBeNull();
    expect(screen.getByText("ذهبي")).toBeTruthy();
    expect(screen.getByText("وصلت بطاقتك للبائع، وهو يربطها بحسابك الآن.")).toBeTruthy();
    // لا محفظة مفعّلة بعد على الخادم: يبقى الباركود على الشاشة مع إرشاد.
    expect(screen.queryByRole("link", { name: /Wallet/ })).toBeNull();
    expect(screen.getByText(/صوّر الشاشة/)).toBeTruthy();
  });

  it("reuses the card saved on this phone instead of creating another", async () => {
    localStorage.setItem(walletTicketKey, "saved-ticket");
    const fetchMock = vi.fn(async (url: string, init?: RequestInit) => {
      if (init?.method === "POST") {
        expect(JSON.parse(String(init.body))).toEqual({ ticket: "saved-ticket" });
        return { ok: true, json: async () => ({ kind: "Counter", delivered: false, ticket: "saved-ticket-2", googleUrl: null, appleUrl: null, card }) };
      }
      expect(String(url)).toContain("ticket=saved-ticket");
      return { ok: true, json: async () => ({ kind: "Counter", hasCard: true }) };
    });
    vi.stubGlobal("fetch", fetchMock);
    render(<MembershipCardPage pathname="/membership/card/counter-token" />);

    await waitFor(() => expect(screen.getByText("بطاقتك جاهزة")).toBeTruthy());
    expect(screen.getByText(/صوّر الشاشة/)).toBeTruthy();
    expect(localStorage.getItem(walletTicketKey)).toBe("saved-ticket-2");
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
    const activate = await screen.findByRole("button", { name: "تفعيل العضوية بالبصمة" });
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
});
