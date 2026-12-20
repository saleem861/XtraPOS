import { describe, expect, it } from "vitest";
import {
  applyLadder,
  cleanItemNumber,
  composeName,
  findValue,
  matchValues,
  priceLadder,
  roundHalf,
  failureText,
  serverErrorText,
  statusReason,
  type AttributeKindList,
  type AttributeValue,
} from "./itemCreate";

function value(text: string, excludeFromName = false, sortOrder = 10): AttributeValue {
  return { attributeValueId: text, value: text, excludeFromName, sortOrder };
}

const kinds: AttributeKindList[] = [
  { kindCode: "Type", displayName: "النوع", nameOrder: 1, isRequired: true, sortOrder: 10, values: [value("معسل")] },
  { kindCode: "Manufacturer", displayName: "المصنع", nameOrder: 2, isRequired: false, sortOrder: 20, values: [value("الضحى"), value("عام", true)] },
  { kindCode: "Taste", displayName: "النكهة", nameOrder: 3, isRequired: false, sortOrder: 30, values: [value("تفاحتين")] },
  { kindCode: "Color", displayName: "اللون", nameOrder: 4, isRequired: false, sortOrder: 40, values: [value("عادي", true)] },
  { kindCode: "Size", displayName: "الحجم", nameOrder: 5, isRequired: false, sortOrder: 50, values: [value("250 غرام")] },
  { kindCode: "Packing", displayName: "التبكيت", nameOrder: 6, isRequired: false, sortOrder: 60, values: [value("علبة")] },
];

describe("item create helpers", () => {
  it("composes the name in order and skips values excluded from names", () => {
    expect(composeName({ Type: "معسل", Manufacturer: "الضحي", Taste: "تفاحتين", Color: "عادي", Size: "250 غرام", Packing: "علبة" }, kinds))
      .toBe("معسل الضحى تفاحتين 250 غرام علبة");
    expect(composeName({ Type: "معسل", Manufacturer: "عام" }, kinds)).toBe("معسل");
    expect(composeName({}, kinds)).toBe("");
  });

  it("matches list values without hamza or teh marbuta differences", () => {
    const list = [value("الضحى"), value("المزايا"), value("ضحى الشام")];
    expect(findValue(list, " الضحي ")?.value).toBe("الضحى");
    expect(findValue(list, "النخلة")).toBeNull();
    expect(matchValues(list, "ضح").map((item) => item.value)).toEqual(["ضحى الشام", "الضحى"]);
  });

  it("computes the legacy price ladder and rounds to the nearest half", () => {
    expect(priceLadder(6, 12)).toEqual({ SpecialCustomer: 10.5, Price3: 9.5, Price2: 8.5, Price1: 7.5, MajorCustomer: 6.5 });
    expect(priceLadder(null, 12)).toBeNull();
    expect(priceLadder(6, 0)).toBeNull();
    expect([roundHalf(0.25), roundHalf(0.75), roundHalf(1.25), roundHalf(7.4)]).toEqual([0, 1, 1, 7.5]);
  });

  it("keeps manually edited prices when the ladder is recalculated", () => {
    const next = applyLadder({ SpecialCustomer: "11", Price3: "1" }, new Set(["SpecialCustomer"]), "6", "12");
    expect(next).toEqual({ SpecialCustomer: "11", Price3: "9.5", Price2: "8.5", Price1: "7.5", MajorCustomer: "6.5" });
    expect(applyLadder({ Price3: "4" }, new Set(), "", "12")).toEqual({ Price3: "4" });
  });

  it("cleans item numbers to latin digits without spaces", () => {
    expect(cleanItemNumber(" ٤٥ ٢١ ")).toBe("4521");
  });

  it("shows the server message and skips generic English problem titles", () => {
    expect(serverErrorText({ message: "قاعدة المركز لم تُحدَّث بعد لإضافة الأصناف." }, "تعذر حفظ الصنف.")).toBe("قاعدة المركز لم تُحدَّث بعد لإضافة الأصناف.");
    expect(serverErrorText({ title: "Internal Server Error" }, "تعذر حفظ الصنف.")).toBe("تعذر حفظ الصنف.");
    expect(serverErrorText({ detail: "عمود مفقود" }, "تعذر حفظ الصنف.")).toBe("عمود مفقود");
  });

  it("names the invalid fields from a validation problem", () => {
    const body = { title: "One or more validation errors occurred.", errors: { "$.prices[0].price": ["bad"], ItemNumber: ["required"] } };
    expect(serverErrorText(body, "تعذر حفظ الصنف.")).toBe("قيمة غير صحيحة أو ناقصة في: السعر، رقم الصنف. صحّحها ثم احفظ.");
  });

  it("explains a failure by its status when the server sends no Arabic text", async () => {
    expect(statusReason(403)).toContain("صلاحية");
    expect(statusReason(409)).toContain("من جهاز آخر");
    expect(statusReason(503)).toContain("غير متاح");
    expect(statusReason(500)).toContain("لم يُحفظ شيء");
    expect(await failureText(new Response("", { status: 500 }), "تعذر حفظ الصنف.")).toBe(statusReason(500));
    expect(await failureText(new Response(JSON.stringify({ message: "رقم الصنف محجوز لصنف آخر." }), { status: 409 }), "x")).toBe("رقم الصنف محجوز لصنف آخر.");
    expect(await failureText(new Response("", { status: 401 }), "x")).toBe("انتهت الجلسة. سجّل الدخول مرة أخرى.");
  });
});
