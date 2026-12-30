import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { AttributeKindList, CreateItemInput, ItemCreateClient, ItemCreateSetup, ItemFullView, UpdateItemFullInput } from "../api/itemCreate";
import type { ItemCatalogClient } from "../catalog/types";
import type { DeviceSession } from "../types/setup";
import { formFromFull, ItemCreateScreen } from "./ItemCreateScreen";

afterEach(() => { cleanup(); window.localStorage.clear(); });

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
    suggestedInventoryPage: 12,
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
    const toast = (await screen.findByText("تم حفظ الصنف بنجاح")).closest('[role="status"]')!;
    expect(toast.textContent).toContain("4521 — معسل الضحى تفاحتين");
    // على الحاسوب يعود المؤشر إلى رقم الصنف للصنف التالي.
    await waitFor(() => expect(document.activeElement).toBe(field(/رقم الصنف/)));
    fireEvent.click(screen.getByText("تم حفظ الصنف بنجاح"));
    expect(screen.queryByText("تم حفظ الصنف بنجاح")).toBeNull();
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
    const dialog = await screen.findByRole("alertdialog", { name: "لم يُحفظ الصنف" });
    expect(dialog.textContent).toContain("«أراجيل» غير موجودة في قائمة التصنيف");
    expect(created).toHaveLength(0);
    fireEvent.click(within(dialog).getByRole("button", { name: "حسناً" }));
    expect(screen.queryByRole("alertdialog")).toBeNull();
  });

  it("shows why a new item was not saved in a popup", async () => {
    const { client } = fakeClient();
    client.create = vi.fn(async () => { throw new Error("رقم الصنف محجوز لصنف آخر. اختر رقماً آخر."); });
    render(<ItemCreateScreen session={session} client={client} onBack={() => undefined} />);
    await waitFor(() => expect(field(/رقم الصنف/).value).toBe(""));
    fireEvent.change(field(/رقم الصنف/), { target: { value: "4521" } });
    fireEvent.blur(field(/رقم الصنف/));
    fireEvent.change(field(/^النوع/), { target: { value: "معسل" } });
    fireEvent.change(field(/^التصنيف \*$/), { target: { value: "معسلات" } });
    fireEvent.change(field(/^العادي/), { target: { value: "10" } });
    fireEvent.click(screen.getByLabelText("مهم"));
    fireEvent.click(screen.getByRole("button", { name: "حفظ الصنف" }));

    const dialog = await screen.findByRole("alertdialog", { name: "لم يُحفظ الصنف" });
    expect(dialog.textContent).toContain("رقم الصنف محجوز لصنف آخر. اختر رقماً آخر.");
    // Escape يغلقها، والنموذج يبقى كما هو لتصحيحه.
    fireEvent.keyDown(dialog, { key: "Escape" });
    expect(screen.queryByRole("alertdialog")).toBeNull();
    expect(field(/رقم الصنف/).value).toBe("4521");
  });

  it("replaces an English browser error with a clear Arabic reason", async () => {
    const { client } = fakeClient();
    client.create = vi.fn(async () => { throw new TypeError("Failed to fetch"); });
    render(<ItemCreateScreen session={session} client={client} onBack={() => undefined} />);
    await waitFor(() => expect(field(/رقم الصنف/).value).toBe(""));
    fireEvent.change(field(/رقم الصنف/), { target: { value: "4521" } });
    fireEvent.blur(field(/رقم الصنف/));
    fireEvent.change(field(/^النوع/), { target: { value: "معسل" } });
    fireEvent.change(field(/^التصنيف \*$/), { target: { value: "معسلات" } });
    fireEvent.change(field(/^العادي/), { target: { value: "10" } });
    fireEvent.click(screen.getByLabelText("مهم"));
    fireEvent.click(screen.getByRole("button", { name: "حفظ الصنف" }));

    const dialog = await screen.findByRole("alertdialog");
    expect(dialog.textContent).not.toContain("Failed to fetch");
    expect(dialog.textContent).toContain("تعذر حفظ الصنف");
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
    fireEvent.mouseDown(type);
    const option = await screen.findByRole("option", { name: "فحم" });
    fireEvent.mouseEnter(option);
    fireEvent.keyDown(type, { key: "Enter" });
    expect(field(/^النوع/).value).toBe("فحم");
  });
  it("does not open a list when the field only receives focus", async () => {
    const { client } = fakeClient();
    render(<ItemCreateScreen session={session} client={client} onBack={() => undefined} />);
    await waitFor(() => expect(field(/رقم الصنف/).value).toBe(""));
    const type = field(/^النوع/);
    fireEvent.focus(type);
    expect(screen.queryByRole("option", { name: "فحم" })).toBeNull();
    fireEvent.keyDown(type, { key: "ArrowDown" });
    expect(await screen.findByRole("option", { name: "فحم" })).toBeTruthy();
  });

  it("starts at the suggested inventory page and moves to the next page after each save", async () => {
    const { client, created } = fakeClient();
    render(<ItemCreateScreen session={session} client={client} onBack={() => undefined} />);
    const page = () => screen.getByLabelText("صفحة الجرد") as HTMLSelectElement;
    await waitFor(() => expect(page().value).toBe("12"));
    expect(screen.queryByRole("option", { name: "بلا صفحة" })).toBeNull();

    fireEvent.change(field(/رقم الصنف/), { target: { value: "4521" } });
    fireEvent.blur(field(/رقم الصنف/));
    fireEvent.change(field(/^النوع/), { target: { value: "معسل" } });
    fireEvent.change(field(/^التصنيف \*$/), { target: { value: "معسلات" } });
    fireEvent.change(field(/^العادي/), { target: { value: "10" } });
    fireEvent.click(screen.getByRole("button", { name: "حفظ الصنف" }));
    await waitFor(() => expect(created).toHaveLength(1));
    expect(created[0]).toMatchObject({ inventoryImportant: false, inventoryPage: 12 });
    // بعد 12 يعود إلى 1.
    await waitFor(() => expect(page().value).toBe("1"));
  });

  it("copies the properties and pastes them into a new item with its own unit", async () => {
    const { client } = fakeClient();
    render(<ItemCreateScreen session={session} client={client} onBack={() => undefined} />);
    await waitFor(() => expect(field(/رقم الصنف/).value).toBe(""));
    const paste = () => screen.getByRole("button", { name: "لصق الخصائص" }) as HTMLButtonElement;
    expect(paste().disabled).toBe(true);

    fireEvent.change(field(/رقم الصنف/), { target: { value: "4521" } });
    fireEvent.blur(field(/رقم الصنف/));
    fireEvent.change(field(/^النوع/), { target: { value: "معسل" } });
    fireEvent.change(field(/^المصنع/), { target: { value: "الضحى" } });
    fireEvent.change(field(/^العادي/), { target: { value: "12" } });
    fireEvent.change(field(/عدد الوحدات/), { target: { value: "6" } });
    fireEvent.click(screen.getByRole("button", { name: "نسخ الخصائص" }));
    expect(paste().disabled).toBe(false);

    fireEvent.click(screen.getByRole("button", { name: "صنف جديد" }));
    expect(field(/^النوع/).value).toBe("");
    fireEvent.change(field(/رقم الصنف/), { target: { value: "4600" } });
    fireEvent.click(paste());
    expect(field(/^النوع/).value).toBe("معسل");
    expect(field(/^المصنع/).value).toBe("الضحى");
    expect(field(/^العادي/).value).toBe("12");
    expect(field(/رقم الصنف/).value).toBe("4600");
    expect(field(/عدد الوحدات/).value).toBe("1");
    expect(field(/رقم الوحدة/).value).toBe("4600");
    expect(field(/اسم الوحدة/).value).toBe("معسل الضحى");
  });

  it("offers to define an unknown internal unit priced from the package", async () => {
    const { client, created } = fakeClient();
    const catalog = {
      loadItems: vi.fn(async () => ({ items: [], totalCount: 0, page: 1, pageSize: 5 })),
      loadInventory: vi.fn(),
      loadEditForm: vi.fn(),
      loadMovements: vi.fn(async () => []),
    } as unknown as ItemCatalogClient;
    render(<ItemCreateScreen session={session} client={client} catalog={catalog} onBack={() => undefined} />);
    await waitFor(() => expect(field(/رقم الصنف/).value).toBe(""));
    fireEvent.change(field(/رقم الصنف/), { target: { value: "4521" } });
    fireEvent.blur(field(/رقم الصنف/));
    fireEvent.change(field(/^النوع/), { target: { value: "معسل" } });
    fireEvent.change(field(/^التصنيف \*$/), { target: { value: "معسلات" } });
    fireEvent.change(field("التكلفة"), { target: { value: "10" } });
    fireEvent.change(field("الجملة"), { target: { value: "11" } });
    fireEvent.change(field(/^العادي/), { target: { value: "13" } });
    fireEvent.change(field(/عدد الوحدات/), { target: { value: "4" } });
    fireEvent.change(field(/رقم الوحدة/), { target: { value: "4522" } });
    fireEvent.blur(field(/رقم الوحدة/));

    expect(await screen.findByText("سيتم تعريف هذا الصنف وتسعيره بناءً على خصائص الصنف الجديد.")).toBeTruthy();
    const dialog = within(screen.getByRole("dialog"));
    expect(dialog.getByText("2.5")).toBeTruthy();
    expect(dialog.getByText("4")).toBeTruthy();
    expect(dialog.getByText("3")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "إضافة" }));
    await waitFor(() => expect(created).toHaveLength(1));
    expect(created[0]).toMatchObject({ itemNumber: "4522", unitsPerPackage: 1, unitCost: 2.5, inventoryPage: 12 });
    expect(created[0].prices).toContainEqual({ priceCode: "Price0", price: 4 });
    expect(created[0].prices).toContainEqual({ priceCode: "Dealer", price: 3 });
    await waitFor(() => expect(screen.queryByText("سيتم تعريف هذا الصنف وتسعيره بناءً على خصائص الصنف الجديد.")).toBeNull());
    expect(field(/رقم الوحدة/).value).toBe("4522");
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
    const catalog = { loadInventory: vi.fn(), loadEditForm: vi.fn(), loadMovements: vi.fn(async () => []), loadReorder: vi.fn() } as unknown as ItemCatalogClient;
    render(<ItemCreateScreen mode="edit" itemId="i9" client={client} catalog={catalog} onBack={() => undefined} />);

    await waitFor(() => expect(field(/رقم الصنف/).value).toBe("4521"));
    expect(field(/رقم الصنف/).readOnly).toBe(true);
    expect(screen.queryByRole("tab")).toBeNull();
    expect(screen.queryByLabelText("التكلفة")).toBeNull();
    expect(screen.getByRole("button", { name: "المخزون" })).toBeTruthy();
    expect(screen.getByRole("button", { name: "الحركة" })).toBeTruthy();
    expect(screen.getByRole<HTMLButtonElement>("button", { name: "سرعة الصنف" }).disabled).toBe(false);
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
    expect(await screen.findByText("تم حفظ الصنف بنجاح")).toBeTruthy();
  });

  it("offers to price the linked units after a price change and opens another unit", async () => {
    const { client } = fakeClient();
    const view: ItemFullView = {
      itemId: "piece", itemNumber: "10", itemName: "حبة", nameIsManual: true,
      itemType: "معسل", classification: "معسلات",
      isActive: true, isProhibited: false, isPublishedOnline: false, rowVersion: "rv1",
      prices: [{ priceCode: "Price0", priceName: "العادي", price: 10 }, { priceCode: "Dealer", priceName: "الجملة", price: 8 }],
      unitsPerPackage: 1, internalUnitItemNumber: "10", costVisible: true, unitCost: 6,
      inventoryImportant: false, inventoryPage: 3, canEdit: true, readOnly: false,
    };
    const inputs: UpdateItemFullInput[] = [];
    client.loadFull = vi.fn(async () => view);
    client.saveFull = vi.fn(async (_id: string, input: UpdateItemFullInput) => { inputs.push(input); return { rowVersion: "rv2" }; });
    client.loadLinkedUnits = vi.fn(async () => [
      { itemId: "piece", itemNumber: "10", itemName: "حبة", pieces: 1, isActive: true, unitCost: 6, prices: [{ priceCode: "Price0", price: inputs.length ? 12 : 10 }, { priceCode: "Dealer", price: 8 }] },
      { itemId: "carton", itemNumber: "11", itemName: "كرتونة", pieces: 10, isActive: true, unitCost: 60, prices: [{ priceCode: "Price0", price: 95 }, { priceCode: "Dealer", price: 70 }] },
    ]);
    client.saveLinkedPrices = vi.fn(async () => undefined);
    const catalog = { loadInventory: vi.fn(), loadEditForm: vi.fn(), loadMovements: vi.fn(async () => []) } as unknown as ItemCatalogClient;
    const open = vi.fn();
    render(<ItemCreateScreen mode="edit" itemId="piece" client={client} catalog={catalog} onBack={() => undefined} onOpenItem={open} />);

    const card = await screen.findByRole("region", { name: "الوحدات المرتبطة" });
    fireEvent.click(within(card).getByRole("button", { name: /كرتونة/ }));
    expect(open).toHaveBeenCalledWith("carton");

    // حفظ بلا تغيير سعر ولا تكلفة: لا نافذة، والتكلفة لا تُرسل.
    fireEvent.click(screen.getByRole("button", { name: "حفظ" }));
    expect(await screen.findByText("تم حفظ الصنف بنجاح")).toBeTruthy();
    expect(inputs[0].unitCost).toBeNull();
    expect(screen.queryByRole("dialog", { name: "تسعير الوحدات المرتبطة" })).toBeNull();

    fireEvent.change(field(/^العادي/), { target: { value: "12" } });
    fireEvent.click(screen.getByRole("button", { name: "حفظ" }));
    const dialog = await screen.findByRole("dialog", { name: "تسعير الوحدات المرتبطة" });
    const retail = within(dialog).getByLabelText("العادي للصنف 11") as HTMLInputElement;
    expect(retail.value).toBe("114");
    fireEvent.change(retail, { target: { value: "125" } });
    expect(dialog.textContent).toContain("العادي أغلى من شراء وحداتها منفردة");
    fireEvent.change(retail, { target: { value: "110" } });
    fireEvent.click(within(dialog).getByRole("button", { name: "حفظ الأسعار المحددة" }));
    expect(await screen.findByText("تم حفظ أسعار الوحدات")).toBeTruthy();
    expect(client.saveLinkedPrices).toHaveBeenCalledWith("piece", [{ itemId: "carton", prices: expect.arrayContaining([{ priceCode: "Price0", price: 110 }, { priceCode: "Dealer", price: 70 }]) }]);
    expect(screen.getByRole("region", { name: "الوحدات المرتبطة" }).textContent).toContain("110");
  });

  it("does not open the phone keypad after saving", async () => {
    const agent = vi.spyOn(window.navigator, "userAgent", "get").mockReturnValue("Mozilla/5.0 (Linux; Android 14)");
    try {
      const { client } = fakeClient();
      render(<ItemCreateScreen session={session} client={client} onBack={() => undefined} />);
      await waitFor(() => expect(document.activeElement).toBe(field(/رقم الصنف/)));
      fireEvent.change(field(/رقم الصنف/), { target: { value: "4521" } });
      fireEvent.change(field(/^النوع/), { target: { value: "معسل" } });
      fireEvent.change(field(/^التصنيف \*$/), { target: { value: "معسلات" } });
      fireEvent.change(field(/^العادي/), { target: { value: "10" } });
      fireEvent.click(screen.getByRole("button", { name: "حفظ الصنف" }));
      expect(await screen.findByText("تم حفظ الصنف بنجاح")).toBeTruthy();
      expect(field(/رقم الصنف/).value).toBe("");
      expect(document.activeElement).toBe(document.body);
    } finally {
      agent.mockRestore();
    }
  });

  it("shows why the edits were not saved in a popup", async () => {
    const { client } = fakeClient();
    const view: ItemFullView = {
      itemId: "i9", itemNumber: "4521", itemName: "معسل الضحى", nameIsManual: false,
      itemType: "معسل", manufacturer: "الضحى", classification: "معسلات",
      isActive: true, isProhibited: false, isPublishedOnline: false, rowVersion: "rv1",
      prices: [{ priceCode: "Price0", priceName: "السعر العادي", price: 12 }],
      unitsPerPackage: 1, internalUnitItemNumber: "4521", costVisible: false, unitCost: null,
      inventoryImportant: false, inventoryPage: 3, canEdit: true, readOnly: false,
    };
    client.loadFull = vi.fn(async () => view);
    client.saveFull = vi.fn(async () => { throw new Error("عُدِّل هذا الصنف من جهاز آخر بعد أن فتحته. أعد فتح الصنف ثم أدخل تعديلك واحفظ."); });
    const catalog = { loadInventory: vi.fn(), loadEditForm: vi.fn(), loadMovements: vi.fn(async () => []) } as unknown as ItemCatalogClient;
    render(<ItemCreateScreen mode="edit" itemId="i9" client={client} catalog={catalog} onBack={() => undefined} />);
    await waitFor(() => expect(field(/رقم الصنف/).value).toBe("4521"));

    fireEvent.change(field(/^العادي/), { target: { value: "13" } });
    fireEvent.click(screen.getByRole("button", { name: "حفظ" }));
    const dialog = await screen.findByRole("alertdialog", { name: "لم تُحفظ تعديلات الصنف" });
    expect(dialog.textContent).toContain("عُدِّل هذا الصنف من جهاز آخر");
    expect(field(/^العادي/).value).toBe("13");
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
