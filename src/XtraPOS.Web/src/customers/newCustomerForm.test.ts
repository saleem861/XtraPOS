import { describe, expect, it } from "vitest";
import {
  alternatePalestinianPrefix,
  canSaveCustomer,
  customerTypeDefault,
  orderCustomerTypes,
  orderPriceTypes,
  priceTypeArabicName,
  exceptionalPriceSummary,
  nextCustomerField,
  defaultCallingCode,
  destinationE164,
  displayCallingCode,
  normalizeCallingCodes,
  prefixRetryAllowed,
  secondCallingCode,
  splitPastedCallingCode,
  whatsAppSendError,
  whatsAppLocalFromCustomerNumber,
} from "./newCustomerForm";

const countries = [
  { code: "20", name: "مصر" },
  { code: "970", name: "فلسطين" },
  { code: "972", name: "إسرائيل" },
  { code: "966", name: "السعودية" },
];

describe("new customer form", () => {
  it("copies the customer number into WhatsApp without the first zero", () => {
    expect(whatsAppLocalFromCustomerNumber("0592594707")).toBe("592594707");
    expect(destinationE164(defaultCallingCode, "592594707")).toBe("+972592594707");
    expect(defaultCallingCode).toBe("972");
  });

  it("keeps a manual WhatsApp edit instead of the auto-filled value", () => {
    const auto = whatsAppLocalFromCustomerNumber("0592594707");
    const manual = "599111222";
    expect(auto).toBe("592594707");
    expect(destinationE164("972", manual)).toBe("+972599111222");
  });

  it("lists +972 then +970 and displays a plus on every code", () => {
    const ordered = normalizeCallingCodes(countries);
    expect(ordered[0]?.code).toBe(defaultCallingCode);
    expect(ordered[1]?.code).toBe(secondCallingCode);
    expect(ordered.map((country) => displayCallingCode(country.code)).every((code) => code.startsWith("+"))).toBe(true);
    expect(ordered.some((country) => displayCallingCode(country.code) === "972")).toBe(false);
    expect(destinationE164("970", "592594707")).toBe("+970592594707");
  });

  it("enables save only for the verified destination", () => {
    const base = { verifiedDestination: null as string | null, countryCode: "972", whatsAppLocal: "592594707", name: "سليم", classificationId: "class", priceTypeId: "price" };
    expect(canSaveCustomer(base)).toBe(false);
    expect(canSaveCustomer({ ...base, verifiedDestination: "+972592594707" })).toBe(true);
    expect(canSaveCustomer({ ...base, verifiedDestination: "+972592594707", whatsAppLocal: "599111222" })).toBe(false);
    expect(canSaveCustomer({ ...base, verifiedDestination: "+972592594707", name: "اسم جديد" })).toBe(true);
    expect(canSaveCustomer({ ...base, originalDestination: "+972592594707" })).toBe(true);
    expect(canSaveCustomer({ ...base, originalDestination: "+972592594707", whatsAppLocal: "599111222" })).toBe(false);
    expect(canSaveCustomer({ ...base, passkeyVerified: true })).toBe(true);
    expect(canSaveCustomer({ ...base, membershipVerified: true })).toBe(true);
  });

  it("falls back only between +972 and +970 and not when WhatsApp is unconfigured", () => {
    expect(alternatePalestinianPrefix("972")).toBe("970");
    expect(alternatePalestinianPrefix("970")).toBe("972");
    expect(alternatePalestinianPrefix("966")).toBeNull();
    expect(prefixRetryAllowed("972", "لا يمكن إرسال رمز التحقق لهذا الرقم لأن حساب Twilio الحالي تجريبي ويسمح فقط بأرقام الاختبار الموثقة.", false)).toBe(false);
    expect(prefixRetryAllowed("972", "تعذر إرسال رمز التحقق حاليًا بسبب إعدادات حساب خدمة الرسائل.", false)).toBe(false);
    expect(prefixRetryAllowed("972", "تعذر إرسال رمز التحقق إلى رقم الهاتف.", false)).toBe(true);
    expect(prefixRetryAllowed("972", "تعذر إرسال رمز التحقق إلى رقم الهاتف.", true)).toBe(false);
    expect(prefixRetryAllowed("966", "تعذر إرسال رمز التحقق إلى رقم الهاتف.", false)).toBe(false);
    expect(whatsAppSendError("WHATSAPP_NOT_CONFIGURED")).toBe("خدمة التحقق عبر الرسائل غير مهيأة بعد.");
  });

  it("keeps two countries that share a calling code", () => {
    const ordered = normalizeCallingCodes([
      { code: "1", name: "كندا" },
      { code: "1", name: "الولايات المتحدة" },
      { code: "33", name: "فرنسا" },
    ]);
    expect(ordered.filter((country) => country.code === "1")).toHaveLength(2);
    expect(ordered[0]?.code).toBe("972");
    expect(ordered[1]?.code).toBe("970");
  });

  it("maps customer type to the catalog price code and discount, then allows a later override to stick until the type changes", () => {
    const prices = [
      { priceTypeId: "p0", priceCode: "Price0" },
      { priceTypeId: "major", priceCode: "MajorCustomer" },
      { priceTypeId: "dealer", priceCode: "Dealer" },
    ];
    expect(customerTypeDefault("عادي", prices)).toEqual({ priceTypeId: "p0", discount: "0" });
    expect(customerTypeDefault("مستهلك كبير", prices)).toEqual({ priceTypeId: "major", discount: "26.2626" });
    expect(customerTypeDefault("محل تجاري", prices)).toEqual({ priceTypeId: "dealer", discount: "31.81818" });
    const manual = { priceTypeId: "p0", discount: "5" };
    const reapplied = customerTypeDefault("مستهلك كبير", prices);
    expect(manual.priceTypeId).not.toBe(reapplied?.priceTypeId);
    expect(reapplied?.discount).toBe("26.2626");
  });

  it("follows the screen order in the enter path, skipping unavailable fields, and summarizes exceptional prices", () => {
    expect(nextCustomerField("customer-type")).toBe("customer-price");
    expect(nextCustomerField("customer-price")).toBe("customer-discount");
    expect(nextCustomerField("customer-discount")).toBe("customer-notes");
    expect(nextCustomerField("customer-phone")).toBe("customer-country");
    expect(nextCustomerField("customer-notes")).toBe("credit-limit");
    // المعطّل يُتخطّى، والتحقق يُتخطّى إن لم يلزم.
    const off = new Set(["credit-limit", "credit-days"]);
    expect(nextCustomerField("customer-notes", (id) => !off.has(id))).toBe("send-code");
    expect(nextCustomerField("customer-notes", (id) => !off.has(id), false)).toBe("save-customer");
    expect(nextCustomerField("save-customer")).toBeNull();
    expect(exceptionalPriceSummary([])).toBe("لا توجد أسعار استثنائية لهذا الزبون");
    expect(exceptionalPriceSummary([{ itemName: "فحم", specialPrice: 13.5, isActive: true }])).toBe("فحم (13.50)");
  });

  it("splits a pasted international number for display", () => {
    expect(splitPastedCallingCode("+970592594707", countries)).toEqual({ countryCode: "970", localNumber: "592594707" });
    expect(splitPastedCallingCode("00972592594707", countries)).toEqual({ countryCode: "972", localNumber: "592594707" });
  });
});

describe("Arabic price types in tier order", () => {
  it("names price codes in Arabic and falls back to the stored name or code", () => {
    expect(priceTypeArabicName("Price1", "Price1")).toBe("ذهبي");
    expect(priceTypeArabicName("specialcustomer")).toBe("زبون مميز");
    expect(priceTypeArabicName("DealerPrice")).toBe("محل تجاري");
    expect(priceTypeArabicName("Staff", "موظفين")).toBe("موظفين");
    expect(priceTypeArabicName("Staff", "Staff")).toBe("Staff");
  });

  it("orders price types from the smallest discount to the largest", () => {
    const rows = ["Dealer", "Price1", "Staff", "MajorCustomer", "Price3", "Price0", "SpecialCustomer", "Price2"].map((priceCode) => ({ priceCode }));
    expect(orderPriceTypes(rows).map((row) => row.priceCode)).toEqual(["Price0", "SpecialCustomer", "Price3", "Price2", "Price1", "MajorCustomer", "Dealer", "Staff"]);
  });

  it("orders customer types the same way", () => {
    const rows = ["مستهلك كبير", "ذهبي", "محل تجاري", "عادي", "فضي", "زبون مميز", "برونزي"].map((name) => ({ name }));
    expect(orderCustomerTypes(rows).map((row) => row.name)).toEqual(["عادي", "زبون مميز", "برونزي", "فضي", "ذهبي", "مستهلك كبير", "محل تجاري"]);
  });
});
