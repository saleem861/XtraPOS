// @vitest-environment jsdom
import { webcrypto } from "node:crypto";
import { afterEach, beforeAll, describe, expect, it, vi } from "vitest";
import { appCodeOf, claimMemberCard, memberMessageLink, memberOtp, memberPending, readMemberCards, shopWhatsAppLink } from "./memberOtp";

beforeAll(() => { if (!globalThis.crypto?.subtle) vi.stubGlobal("crypto", webcrypto); });
afterEach(() => { localStorage.clear(); vi.restoreAllMocks(); });

const shop = "https://wa.me/972500000000?text=" + encodeURIComponent("كود التحقق VP-ABCDEFGH");
const card = { business: "b1", shop: "المحل", phone: "0591111111", key: "dCgT0msMIBfSX16WXPbOPxlalLTVWxNiqj7pInSg4PM=" };

describe("member otp", () => {
  it("computes what the server computes (WhatsAppAppOtpTests)", async () => {
    expect(await memberOtp(card.key, 30_000_000 * 60_000 + 5_000)).toBe("931454");
    expect(await appCodeOf("ab".repeat(32))).toBe("VA-H4B5V3FS96LN");
  });

  it("accepts the shop code only", () => {
    expect(shopWhatsAppLink(shop)).toEqual({ number: "972500000000", message: "كود التحقق VP-ABCDEFGH" });
    expect(shopWhatsAppLink("https://wa.me/972500000000?text=hello")).toBeNull();
    expect(shopWhatsAppLink(shop.replace("wa.me", "evil.example"))).toBeNull();
    expect(shopWhatsAppLink("7290000000000")).toBeNull();
  });

  it("sends the phone fingerprint with the shop code and keeps the card when the message arrives", async () => {
    const link = await memberMessageLink(shopWhatsAppLink(shop)!);
    const text = new URL(link).searchParams.get("text")!;
    expect(text).toMatch(/^كود التحقق VP-ABCDEFGH\nVA-[A-HJ-NP-Z2-9]{12}$/);
    const call = vi.spyOn(globalThis, "fetch").mockResolvedValueOnce(new Response(null, { status: 204 }));
    expect(await claimMemberCard()).toBeNull();
    expect(memberPending()).toBe(true);
    call.mockResolvedValueOnce(new Response(JSON.stringify(card), { status: 200 }));
    expect(await claimMemberCard()).toEqual(card);
    const secret = JSON.parse(String(call.mock.calls[1][1]?.body)).secret as string;
    expect(text.endsWith(await appCodeOf(secret))).toBe(true);
    expect(memberPending()).toBe(false);
    expect(readMemberCards()).toEqual([card]);
  });
});
