import { describe, expect, it } from "vitest";
import { iconPlacement } from "./cardIcon";
import { code128Bars, code128Symbols, readableOn, spacedCardNumber, stampedCardUrl, walletCardNumber, walletCardUrl } from "./walletCard";

describe("wallet membership card", () => {
  it("recognises a card number and nothing else", () => {
    expect(walletCardNumber("9944000000000000")).toBe("9944000000000000");
    expect(walletCardNumber(" 9944 0000 0000 0018\n")).toBe("9944000000000018");
    expect(walletCardNumber("٩٩٤٤٠٠٠٠٠٠٠٠٠٠٠٠")).toBe("9944000000000000");
    // رقم تحقق خاطئ، باركود صنف، رقم زبون، نص.
    expect(walletCardNumber("9944000000000001")).toBe("");
    expect(walletCardNumber("6281000123456")).toBe("");
    expect(walletCardNumber("1234000000000000")).toBe("");
    expect(walletCardNumber("99440000000000000")).toBe("");
    expect(walletCardNumber("9944abc000000000")).toBe("");
    expect(walletCardNumber("")).toBe("");
    // الرمز المتغير من بطاقة فُتحت بالبصمة (بادئة 9945) يُعامل كزبون أيضاً.
    expect(walletCardNumber("9945000000000009")).toBe("9945000000000009");
    expect(walletCardNumber("9945000000000000")).toBe("");
    // الرمز الموقّع (تحقق بلا شبكة): 34 رقماً ببادئة 9946، يتحقق الخادم من توقيعه.
    const signed = "9946" + "030412345" + "12345678901" + "0123456789";
    expect(walletCardNumber(signed)).toBe(signed);
    expect(walletCardNumber(signed.slice(0, 33))).toBe("");
    // رمز ولّده هاتف الزبون بلا إنترنت: بادئة 9947.
    expect(walletCardNumber("9947" + signed.slice(4))).toBe("9947" + signed.slice(4));
    expect(walletCardNumber("9948" + signed.slice(4))).toBe("");
  });

  it("places the uploaded logo whole inside the square icon", () => {
    // شعار عريض: يملأ العرض (بهامش) ويتوسط عمودياً دون قص.
    const wide = iconPlacement(1000, 500, 512);
    expect(wide.width).toBe(471);
    expect(wide.height).toBe(236);
    expect(wide.x).toBe(Math.round((512 - 471) / 2));
    expect(wide.y).toBe(138);
    const square = iconPlacement(300, 300, 192);
    expect(square).toEqual({ x: 8, y: 8, width: 177, height: 177 });
  });

  it("points the customer screen code at the card page of the same counter", () => {
    expect(walletCardUrl("https://app.vellpos.com/membership/counter/abc")).toBe("https://app.vellpos.com/membership/card/abc");
    expect(stampedCardUrl("https://app.vellpos.com/membership/card/abc", "0a1b2c3d4e")).toBe("https://app.vellpos.com/membership/card/abc?s=0a1b2c3d4e");
    expect(stampedCardUrl("https://app.vellpos.com/membership/card/abc", null)).toBe("https://app.vellpos.com/membership/card/abc");
  });

  it("encodes digits as Code 128 set C", () => {
    // مثال المعيار: "1234" → Start C (105), 12, 34, check (105 + 12*1 + 34*2) % 103 = 82, Stop.
    expect(code128Symbols("1234")).toEqual([105, 12, 34, 82, 106]);
    expect(code128Symbols("123")).toEqual([]);
    const { bars, width } = code128Bars("9944000000000000");
    // 16 رقماً = 8 رموز + بداية + تحقق (كلٌّ 11 وحدة) + نهاية (13 وحدة).
    expect(width).toBe(10 * 11 + 13);
    expect(bars[0]).toEqual({ x: 0, width: 2 });
    expect(bars.length).toBe(10 * 3 + 4);
  });

  it("formats the number and picks a readable text colour", () => {
    expect(spacedCardNumber("9944000000000000")).toBe("9944 0000 0000 0000");
    expect(readableOn("#1F3A5F")).toBe("#ffffff");
    expect(readableOn("#FFF4C2")).toBe("#14181f");
  });
});

describe("unlinked wallet card shown to the cashier", () => {
  it("gives the name and phone back for the new customer screen", async () => {
    const { walletAccountParts } = await import("./walletCard");
    expect(walletAccountParts("بطاقة محفظة · أحمد خليل · 0599123456 · …0000")).toEqual({ name: "أحمد خليل", phone: "0599123456" });
    expect(walletAccountParts("بطاقة محفظة · أحمد خليل · …0000")).toEqual({ name: "أحمد خليل", phone: "" });
    expect(walletAccountParts("بطاقة محفظة · …0000")).toBeNull();
    expect(walletAccountParts("someone@gmail.com")).toBeNull();
  });
});
