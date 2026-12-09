import { describe, expect, it } from "vitest";
import { buildTransferHtml } from "../inventory/transferPrint";
import { differenceText, draftLinesFrom, quantityError, receiveDifference, receivedError, statusText, totalQuantity, type TransferDetail } from "./transfers";

const line = (quantity: string, received = quantity) => ({ itemNumber: "100", quantity, received });

describe("transfer helpers", () => {
  it("checks the quantity: above zero with at most four decimals", () => {
    expect(quantityError(line("2"))).toBe("");
    expect(quantityError(line("1.25"))).toBe("");
    expect(quantityError(line("1.1"))).toBe("");
    expect(quantityError(line("0"))).toContain("أكبر من صفر");
    expect(quantityError(line("-1"))).toContain("أكبر من صفر");
    expect(quantityError(line("abc"))).toContain("أكبر من صفر");
    expect(quantityError(line("1.00001"))).toContain("أربع خانات");
    expect(quantityError(line("٣"))).toBe("");
  });

  it("allows zero received but not negative", () => {
    expect(receivedError(line("5", "0"))).toBe("");
    expect(receivedError(line("5", "-1"))).toContain("صفر أو أكثر");
  });

  it("sums quantities and shows the receipt difference as shortage or surplus", () => {
    expect(totalQuantity([line("2"), line("1.5"), line("")])).toBe(3.5);
    expect(receiveDifference(line("10", "8"))).toBe(-2);
    expect(differenceText(-2)).toBe("عجز 2");
    expect(differenceText(1)).toBe("زيادة 1");
    expect(differenceText(0)).toBe("مطابق");
  });

  it("names the status by the receipt setting", () => {
    expect(statusText("Received", false)).toBe("مثبتة");
    expect(statusText("Received", true)).toBe("مستلمة");
    expect(statusText("InTransit", true)).toBe("مرسلة، بانتظار الاستلام");
    expect(statusText("Draft", false)).toBe("مسودة");
  });

  it("turns a saved transfer into editable lines, received defaulting to sent", () => {
    const detail = {
      transfer: {},
      lines: [{
        lineId: "l1", lineNumber: 1, itemId: "i1", itemNumber: "100", itemName: "سكر", quantity: 3, receivedQuantity: null,
        unitsPerItem: 12, ownerItemNumber: "101", ownerItemName: "سكر حبة", fromQuantity: 5, toQuantity: 0,
        fromBefore: null, fromAfter: null, toBefore: null, toAfter: null,
      }],
    } as unknown as TransferDetail;
    expect(draftLinesFrom(detail)).toEqual([{
      key: "l1", itemId: "i1", itemNumber: "100", itemName: "سكر", unitsPerItem: 12, ownerItemNumber: "101", quantity: "3", received: "3",
    }]);
  });
});

describe("transfer print", () => {
  const document = {
    companyName: "المتجر",
    transferNumber: 12,
    fromBranchName: "المستودع",
    toBranchName: "فرع نابلس",
    createdAt: "2026-12-09T08:00:00Z",
    statusText: "مثبتة",
    notes: "عاجل",
    userName: "مشرف",
    showReceived: false,
    lines: [{ itemNumber: "100", itemName: "سكر <1كغ>", quantity: 3, received: null }],
  };

  it("prints quantities only, both branches, and escapes text", () => {
    const html = buildTransferHtml(document, "a4");
    expect(html).toContain("تحويل بضاعة");
    expect(html).toContain("رقم 12");
    expect(html).toContain("المستودع");
    expect(html).toContain("فرع نابلس");
    expect(html).toContain("سكر &lt;1كغ&gt;");
    expect(html).toContain("size: A4");
    expect(html).not.toContain("التكلفة");
    expect(html).not.toContain("المستلمة");
  });

  it("prints a small receipt and the received column after receipt", () => {
    const html = buildTransferHtml({ ...document, showReceived: true, lines: [{ ...document.lines[0], received: 2 }] }, "receipt", false);
    expect(html).toContain("80mm");
    expect(html).toContain("الكمية / المستلمة");
    expect(html).not.toContain("window.print()");
  });
});
