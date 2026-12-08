import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { AttributeKindList, CreateItemInput, ItemCreateClient, ItemCreateSetup, ItemFullView, UpdateItemFullInput } from "../api/itemCreate";
import type { ItemCatalogClient } from "../catalog/types";
import type { DeviceSession } from "../types/setup";
import { formFromFull, ItemCreateScreen } from "./ItemCreateScreen";

afterEach(() => cleanup());

const session = {
  deviceId: "d1", businessId: "b", branchId: "br", stationId: "s", deviceName: "المخزن", deviceType: "POS", deviceToken: "token",
  registeredAt: "2026-01-01", businessName: "المتجر", branchName: "المخزن", branchType: "Warehouse", stationName: "كاونتر 1", stationNumber: 1,
} as DeviceSession;

function list(kindCode: AttributeKindList["kindCode"], displayName: string, values: string[], isRequired = false): AttributeKindList {
  return {
    kindCode,
    displayName,
    nameOrder: null,
    isRequired,
    sortOrder: 10,
    values: values.map((value, index) => ({ attributeValueId: `${kindCode}-${index}`, value, excludeFromName: value === "عام", sortOrder: (index + 1) * 10 })),
  };
}

function setup(): ItemCreateSetup {
  return {
    suggestedNumber: "4521",
    kinds: [
      list("Type", "النوع", ["معسل", "فحم"], true),
      list("Manufacturer", "المصنع", ["الضحى", "عام"]),
      list("Taste", "النكهة", ["تفاحتين"]),
      list("Color", "اللون", []),
      list("Size", "الحجم", ["250 غرام"]),
      list("Packing", "التبكيت", []),
      list("Category", "التصنيف", ["معسلات"], true),
      list("CountryOfOrigin", "بلد المنشأ", ["الأردن"]),
      list("Supplier", "المزود", ["مؤسسة الأمل"]),
    ],
    priceTypes: ["Price0", "Dealer", "SpecialCustomer", "Price1", "Price2", "Price3", "MajorCustomer"].map((priceCode, index) => ({ priceCode, priceName: priceCode, sortOrder: index })),
  };
}

function fakeClient() {
  const created: CreateItemInput[] = [];
  const client: ItemCreateClient = {
    setup: vi.fn(async () => setup()),
    create: vi.fn(async (input: CreateItemInput) => {
      created.push(input);
      return { itemId: "i1", itemNumber: input.itemNumber, itemName: input.itemName, existing: false };
    }),
    addValue: vi.fn(async (_kind: string, value: string) => ({ attributeValueId: "new", value, excludeFromName: false, sortOrder: 99 })),
    nextNumber: vi.fn(async (after?: string) => (after ? String(Number(after) + 1) : "400")),
  };
  return { client, created };
}

const field = (label: RegExp | string) => screen.getByLabelText(label) as HTMLInputElement;

describe("ItemCreateScreen", () => {
  it("suggests the next number, composes the name and saves the item with its price ladder", async () => {
    const { client, created } = fakeClient();
    render(<ItemCreateScreen session={session} client={client} onBack={() => undefined} />);

    await waitFor(() => expect(field(/رقم الصنف/).value).toBe(""));
    fireEvent.change(field(/رقم الصنف/), { target: { value: "4521" } });
    fireEvent.blur(field(/رقم الصنف/));
    expect(field(/رقم الوحدة/).value).toBe("4521");
    expect(field(/عدد الوحدات/).value).toBe("1");
    fireEvent.change(field(/^النوع/), { target: { value: "معسل" } });
    fireEvent.change(field(/^المصنع/), { target: { value: "الضحي" } });
    fireEvent.change(field(/^النكهة/), { target: { value: "تفاحتين" } });
    expect(field(/اسم الصنف/).value).toBe("معسل الضحى تفاحتين");

    fireEvent.change(field(/^التصنيف \*$/), { target: { value: "معسلات" } });
    fireEvent.change(field("التكلفة"), { target: { value: "5" } });
    fireEvent.change(field("الجملة"), { target: { value: "6" } });
    fireEvent.change(field(/^العادي/), { target: { value: "12" } });
    expect(field("سعر المميز").value).toBe("10.5");
    expect(field("سعر مستهلك").value).toBe("6.5");

    // السعر المعدَّل يدوياً يثبت عند تغيير العادي.
    fireEvent.change(field("سعر المميز"), { target: { value: "11" } });
    fireEvent.change(field(/^العادي/), { target: { value: "13" } });
    expect(field(/سعر المميز/).value).toBe("11");
    expect(field("سعر برونزي").value).toBe("10");

    fireEvent.click(screen.getByLabelText("مهم"));
    fireEvent.click(screen.getByRole("button", { name: "حفظ الصنف" }));

    await waitFor(() => expect(created).toHaveLength(1));
    const input = created[0];
    expect(input).toMatchObject({
      itemNumber: "4521",
      itemName: "معسل الضحى تفاحتين",
      nameIsManual: false,
      itemType: "معسل",
      manufacturer: "الضحى",
      classification: "معسلات",
      unitCost: 5,
      unitsPerPackage: 1,
      inventoryImportant: true,
      inventoryPage: null,
      isActive: true,
    });
    expect(input.prices).toContainEqual({ priceCode: "Price0", price: 13 });
    expect(input.prices).toContainEqual({ priceCode: "Dealer", price: 6 });
    expect(input.prices).toContainEqual({ priceCode: "SpecialCustomer", price: 11 });
    expect(input.requestId).toBeTruthy();
    expect(await screen.findByText("تم حفظ الصنف: 4521 — معسل الضحى تفاحتين")).toBeTruthy();
    // الحفظ لا يعيد تحميل القوائم كلها: نموذج فارغ فوراً.
    expect(client.setup).toHaveBeenCalledTimes(1);
    expect(field(/رقم الصنف/).value).toBe("");
  });

  it("keeps a manually typed name and refuses values that are not in the list", async () => {
    const { client, created } = fakeClient();
    render(<ItemCreateScreen session={session} client={client} onBack={() => undefined} />);
    await waitFor(() => expect(field(/رقم الصنف/).value).toBe(""));
    fireEvent.change(field(/رقم الصنف/), { target: { value: "4521" } });

    fireEvent.change(field(/^النوع/), { target: { value: "معسل" } });
    fireEvent.change(field(/اسم الصنف/), { target: { value: "معسل خاص" } });
    fireEvent.change(field(/^المصنع/), { target: { value: "الضحى" } });
    expect(field(/اسم الصنف/).value).toBe("معسل خاص");
    expect(screen.getByText("يدوي")).toBeTruthy();

    fireEvent.change(field(/^التصنيف \*$/), { target: { value: "أراجيل" } });
    fireEvent.change(field(/^العادي/), { target: { value: "10" } });
    fireEvent.click(screen.getByRole("button", { name: "حفظ الصنف" }));
    expect((await screen.findByRole("alert")).textContent).toContain("«أراجيل» غير موجودة في قائمة التصنيف");
    expect(created).toHaveLength(0);
  });

  it("adds a new list value with the plus button and selects it", async () => {
    const { client } = fakeClient();
    render(<ItemCreateScreen session={session} client={client} onBack={() => undefined} />);
    await waitFor(() => expect(field(/رقم الصنف/).value).toBe(""));
    fireEvent.change(field(/رقم الصنف/), { target: { value: "4521" } });

    fireEvent.change(field(/^اللون/), { target: { value: "أحمر" } });
    fireEvent.click(screen.getByRole("button", { name: "إضافة إلى قائمة اللون" }));
    const dialog = await screen.findByRole("dialog", { name: "إضافة إلى قائمة اللون" });
    expect((dialog.querySelector("input") as HTMLInputElement).value).toBe("أحمر");
    fireEvent.click(screen.getByRole("button", { name: "حفظ" }));

    await waitFor(() => expect(client.addValue).toHaveBeenCalledWith("Color", "أحمر"));
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    expect(field(/^اللون/).value).toBe("أحمر");
    expect(field(/^اللون/).getAttribute("aria-invalid")).toBeNull();
  });

  it("hides the keyboard until the lists finish loading", async () => {
    const original = window.matchMedia;
    window.matchMedia = ((query: string) => ({
      matches: query.includes("pointer"),
      media: query,
      addEventListener() {},
      removeEventListener() {},
      dispatchEvent() { return false; },
      onchange: null,
      addListener() {},
      removeListener() {},
    })) as unknown as typeof window.matchMedia;
    let release: (value: ItemCreateSetup) => void = () => undefined;
    const pending = new Promise<ItemCreateSetup>((resolve) => { release = resolve; });
    const { client } = fakeClient();
    client.setup = () => pending;
    try {
      render(<ItemCreateScreen session={session} client={client} onBack={() => undefined} />);
      expect(screen.queryByRole("button", { name: /لوحة المفاتيح/ })).toBeNull();
      release(setup());
      expect(await screen.findByRole("button", { name: /لوحة المفاتيح/ })).toBeTruthy();
    } finally {
      window.matchMedia = original;
    }
  });
  it("puts the cursor in the item number once the lists have loaded", async () => {
    const { client } = fakeClient();
    render(<ItemCreateScreen session={session} client={client} onBack={() => undefined} />);
    await waitFor(() => expect(document.activeElement).toBe(field(/رقم الصنف/)));
  });

  it("suggests 400 first, then the next free number, and fills the unit defaults", async () => {
    const { client } = fakeClient();
    render(<ItemCreateScreen session={session} client={client} onBack={() => undefined} />);
    await waitFor(() => expect(field(/رقم الصنف/).value).toBe(""));

    fireEvent.click(screen.getByRole("button", { name: "اقترح" }));
    await waitFor(() => expect(field(/رقم الصنف/).value).toBe("400"));
    expect(client.nextNumber).toHaveBeenLastCalledWith(undefined);
    expect(field(/رقم الوحدة/).value).toBe("400");

    fireEvent.click(screen.getByRole("button", { name: "اقترح" }));
    await waitFor(() => expect(field(/رقم الصنف/).value).toBe("401"));
    expect(client.nextNumber).toHaveBeenLastCalledWith("400");
    expect(field(/رقم الوحدة/).value).toBe("401");

    // رقم الوحدة المعدَّل يدوياً لا يُستبدل عند تغيير رقم الصنف.
    fireEvent.change(field(/رقم الوحدة/), { target: { value: "77" } });
    fireEvent.change(field(/رقم الصنف/), { target: { value: "500" } });
    fireEvent.blur(field(/رقم الصنف/));
    expect(field(/رقم الوحدة/).value).toBe("77");
  });

  it("enters the hovered list value with Enter even when the field is empty", async () => {
    const { client } = fakeClient();
    render(<ItemCreateScreen session={session} client={client} onBack={() => undefined} />);
    await waitFor(() => expect(field(/رقم الصنف/).value).toBe(""));

    const type = field(/^النوع/);
    fireEvent.focus(type);
    const option = await screen.findByRole("option", { name: "فحم" });
    fireEvent.mouseEnter(option);
    fireEvent.keyDown(type, { key: "Enter" });
    expect(field(/^النوع/).value).toBe("فحم");
  });
  it("opens an existing item in the same form for editing, without tabs", async () => {
    const { client } = fakeClient();
    const saved: UpdateItemFullInput[] = [];
    const view: ItemFullView = {
      itemId: "i9", itemNumber: "4521", itemName: "معسل الضحى", nameIsManual: false,
      itemType: "معسل", manufacturer: "الضحى", classification: "معسلات",
      isActive: true, isProhibited: false, isPublishedOnline: false, rowVersion: "rv1",
      prices: [{ priceCode: "Price0", priceName: "السعر العادي", price: 12 }, { priceCode: "Dealer", priceName: "الجملة", price: 6 }, { priceCode: "SpecialCustomer", priceName: "المميز", price: 11 }],
      unitsPerPackage: 1, internalUnitItemNumber: "4521", costVisible: false, unitCost: null,
      inventoryImportant: false, inventoryPage: 3, canEdit: true, readOnly: false,
    };
    client.loadFull = vi.fn(async () => view);
    client.saveFull = vi.fn(async (_id: string, input: UpdateItemFullInput) => { saved.push(input); return { rowVersion: "rv2" }; });
    const catalog = { loadInventory: vi.fn(), loadEditForm: vi.fn(), loadMovements: vi.fn(async () => []) } as unknown as ItemCatalogClient;
    render(<ItemCreateScreen mode="edit" itemId="i9" client={client} catalog={catalog} onBack={() => undefined} />);

    await waitFor(() => expect(field(/رقم الصنف/).value).toBe("4521"));
    expect(field(/رقم الصنف/).readOnly).toBe(true);
    expect(screen.queryByRole("tab")).toBeNull();
    expect(screen.queryByLabelText("التكلفة")).toBeNull();
    expect(screen.getByRole("button", { name: "المخزون" })).toBeTruthy();
    expect(screen.getByRole("button", { name: "الحركة" })).toBeTruthy();
    expect(field(/اسم الصنف/).value).toBe("معسل الضحى");
    // المميز 11 يخالف السلّم (10.5): يبقى مقفلاً.
    expect(field(/سعر المميز/).value).toBe("11");
    expect(field("سعر برونزي").value).toBe("");

    fireEvent.change(field(/^العادي/), { target: { value: "13" } });
    fireEvent.click(screen.getByRole("button", { name: "حفظ" }));
    await waitFor(() => expect(saved).toHaveLength(1));
    expect(saved[0]).toMatchObject({ rowVersion: "rv1", itemName: "معسل الضحى", unitCost: null, inventoryPage: 3, internalUnitItemNumber: "4521" });
    expect(saved[0].prices).toContainEqual({ priceCode: "Price0", price: 13 });
    expect(saved[0].prices).toContainEqual({ priceCode: "SpecialCustomer", price: 11 });
  });
});

describe("formFromFull", () => {
  it("keeps a stored name that differs from the composed one as manual", () => {
    const base: ItemFullView = {
      itemId: "i1", itemNumber: "10", itemName: "اسم قديم", nameIsManual: false, itemType: "معسل",
      isActive: true, isProhibited: false, isPublishedOnline: false, rowVersion: "r",
      prices: [], unitsPerPackage: 12, internalUnitItemNumber: "11", costVisible: true, unitCost: 5.5,
      inventoryImportant: true, inventoryPage: null, canEdit: true, readOnly: false,
    };
    const form = formFromFull(base, setup().kinds);
    expect(form.nameManual).toBe(true);
    expect(form.nameText).toBe("اسم قديم");
    expect(form.units).toBe("12");
    expect(form.unitNumber).toBe("11");
    expect(form.cost).toBe("5.5");
    expect(form.important).toBe(true);
    expect(formFromFull({ ...base, itemName: "معسل" }, setup().kinds).nameManual).toBe(false);
  });
});
