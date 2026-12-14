import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { ShortageClient } from "../api/shortages";
import { FollowUpPanel } from "./ShortagePanels";

afterEach(cleanup);

function setup(supplierName: string) {
  const taskAction = vi.fn(async () => ({}));
  const client = {
    tasks: vi.fn(async () => ({
      from: "2026-12-01",
      to: "2026-12-14",
      counts: { purchase: 1, warehouse: 0, balance: 0, delete: 0, done: 0 },
      rows: [{ itemId: "i1", itemNumber: "100", itemName: "صنف", quantity: 3, tasks: 1, assignedAt: "2026-12-14T08:00:00Z", supplyRequestId: null, requestNumber: null, supplierName: null }],
    })),
    suppliers: vi.fn(async () => ({ suppliers: [{ supplierId: "s1", name: supplierName, phone: null, notes: null, isActive: true }] })),
    taskAction,
  } as unknown as ShortageClient;
  render(<FollowUpPanel client={client} canApprove onMessage={() => {}} onBusy={() => {}} onConfirm={() => {}} />);
  return taskAction;
}

async function refer(text: string) {
  fireEvent.click(await screen.findByRole("button", { name: "إحالة لتاجر" }));
  fireEvent.change(await screen.findByLabelText("التاجر 100"), { target: { value: text } });
  fireEvent.click(screen.getByRole("button", { name: "تثبيت" }));
}

describe("«إحالة لتاجر» ← تثبيت", () => {
  it("يُحيل عند اختيار الاسم كما في الاقتراحات", async () => {
    const taskAction = setup("أبو أحمد");
    await refer("أبو أحمد");
    await waitFor(() => expect(taskAction).toHaveBeenCalledWith({ action: "refer", itemId: "i1", supplierId: "s1" }));
  });

  it("يطابق اسماً مستورداً فيه سطر أو رموز خفية (الاقتراح يحذفها)", async () => {
    const taskAction = setup("شركة\nالنور‏ ");
    await refer("شركةالنور");
    await waitFor(() => expect(taskAction).toHaveBeenCalledWith({ action: "refer", itemId: "i1", supplierId: "s1" }));
  });

  it("الزر لا يُعطَّل، ويُظهر السبب داخل النافذة إن لم يوجد التاجر", async () => {
    const taskAction = setup("أبو أحمد");
    await refer("تاجر غير موجود");
    expect(await screen.findByRole("alert")).toHaveProperty("textContent", expect.stringContaining("لا يوجد تاجر فعّال"));
    expect(taskAction).not.toHaveBeenCalled();
  });
});
