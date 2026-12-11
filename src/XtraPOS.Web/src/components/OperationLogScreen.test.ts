import { describe, expect, it } from "vitest";
import { filterRows, isStuck, toCsv } from "./OperationLogScreen";

const row = (serial: number, status: string, extra: Partial<Record<string, unknown>> = {}) => ({
  serial,
  referenceNumber: `R-${serial}`,
  operationId: `op-${serial}`,
  operationType: "CompletedSale",
  description: `بيعة ${serial}`,
  payload: "{}",
  destinationName: "المركز",
  status,
  resultMessage: "",
  attemptCount: 0,
  createdAt: "2026-12-11T13:15:12Z",
  ...extra,
});

describe("operation log filters", () => {
  const rows = [row(1, "Completed"), row(2, "Pending"), row(3, "Pending"), row(4, "Blocked"), row(5, "Cancelled")];

  it("splits done, open and stuck", () => {
    expect(filterRows(rows, "done", 2).map((r) => r.serial)).toEqual([1, 5]);
    expect(filterRows(rows, "open", 2).map((r) => r.serial)).toEqual([2, 3, 4]);
    expect(filterRows(rows, "stuck", 2).map((r) => r.serial)).toEqual([2, 4]);
    expect(filterRows(rows, "all", 2)).toHaveLength(5);
  });

  it("never marks a completed head as stuck", () => {
    expect(isStuck(row(1, "Completed"), 1)).toBe(false);
  });
});

describe("operation log csv", () => {
  it("adds a BOM, Arabic headers and quotes commas", () => {
    const csv = toCsv([row(7, "Blocked", { resultMessage: "خطأ، \"FK\"" })]);
    expect(csv.startsWith("﻿المرجع,")).toBe(true);
    expect(csv).toContain("R-7");
    expect(csv).toContain("متوقف");
    expect(csv).toContain('"خطأ، ""FK"""');
  });
});
