import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { MembershipCardPage, walletTicketKey } from "./MembershipCardPage";

const card = { number: "9944000000000000", spaced: "9944 0000 0000 0000", name: "أحمد خليل", title: "عالم المدخن", subtitle: "بطاقة عضوية", address: null, background: "#1F3A5F", tier: "عضو" };

describe("MembershipCardPage", () => {
  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
    localStorage.clear();
  });

  it("asks a new customer for a name, then shows the card with a barcode and the wallet button", async () => {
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
    expect(screen.getByRole("link", { name: /Google Wallet/ }).getAttribute("href")).toBe("https://pay.google.com/gp/v/save/jwt");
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

  it("explains an unknown or expired code", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => ({ ok: true, json: async () => ({ kind: "Expired" }) })));
    render(<MembershipCardPage pathname="/membership/card/old-token" />);
    await waitFor(() => expect(screen.getByText("انتهت صلاحية الرمز. اطلب من البائع رمزاً جديداً.")).toBeTruthy());
  });
});
