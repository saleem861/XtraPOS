import { describe, expect, it } from "vitest";
import { allocateOldestFirst, allocationError, allocationsTotal, nextChequeNumber, nextMonth, type StatementInvoice } from "./supplierPayments";

const invoice = (id: string, remaining: number, total = remaining): StatementInvoice => ({
  invoiceId: id, invoiceNumber: 1, total, allocated: total - remaining, remaining, status: remaining === total ? "Unpaid" : "Partial",
});

describe("allocateOldestFirst", () => {
  const invoices = [invoice("a", 100), invoice("b", 50), invoice("c", 70)];

  it("fills the oldest invoice first and stops at the amount", () => {
    expect(allocateOldestFirst(invoices, 120)).toEqual({ a: 100, b: 20 });
  });

  it("never exceeds the remaining of an invoice and leaves the surplus unallocated", () => {
    const result = allocateOldestFirst(invoices, 500);
    expect(result).toEqual({ a: 100, b: 50, c: 70 });
    expect(allocationsTotal(result)).toBe(220);
  });

  it("limits the allocation to the selected invoices", () => {
    expect(allocateOldestFirst(invoices, 90, new Set(["b", "c"]))).toEqual({ b: 50, c: 40 });
  });

  it("skips settled invoices and ignores non-positive amounts", () => {
    expect(allocateOldestFirst([invoice("p", 0, 80), invoice("q", 30)], 20)).toEqual({ q: 20 });
    expect(allocateOldestFirst(invoices, 0)).toEqual({});
    expect(allocateOldestFirst(invoices, -5)).toEqual({});
  });
});

describe("allocationError", () => {
  it("accepts empty and amounts up to the remaining", () => {
    expect(allocationError("", 50)).toBe("");
    expect(allocationError("50", 50)).toBe("");
    expect(allocationError("٢٥٫٥", 50)).toBe("");
  });

  it("refuses zero, text and more than the remaining", () => {
    expect(allocationError("0", 50)).not.toBe("");
    expect(allocationError("abc", 50)).not.toBe("");
    expect(allocationError("50.01", 50)).not.toBe("");
  });
});

describe("nextMonth", () => {
  it("moves the cheque date one month", () => {
    expect(nextMonth("2026-12-06")).toBe("2027-01-06");
    expect(nextMonth("2026-03-15")).toBe("2026-04-15");
  });

  it("keeps the end of the month at the end of the shorter month", () => {
    expect(nextMonth("2026-01-31")).toBe("2026-02-28");
    expect(nextMonth("2028-01-31")).toBe("2028-02-29");
  });

  it("returns an invalid date unchanged", () => {
    expect(nextMonth("")).toBe("");
  });
});

describe("nextChequeNumber", () => {
  it("adds one and keeps leading zeros", () => {
    expect(nextChequeNumber("1001")).toBe("1002");
    expect(nextChequeNumber("000123")).toBe("000124");
    expect(nextChequeNumber("999")).toBe("1000");
    expect(nextChequeNumber("A99")).toBe("A100");
    expect(nextChequeNumber("12-0045")).toBe("12-0046");
  });

  it("has no suggestion without digits", () => {
    expect(nextChequeNumber("")).toBe("");
    expect(nextChequeNumber(undefined)).toBe("");
    expect(nextChequeNumber("ABC")).toBe("");
  });
});
