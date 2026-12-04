import { describe, expect, it } from "vitest";
import { displayIsoDate, formatDate, formatDateTime, formatTime } from "./dateFormat";

describe("date format dd/mm/yyyy (owner, 4 December)", () => {
  it("formats plain dates as local days", () => {
    expect(formatDate("2026-12-04")).toBe("04/12/2026");
    expect(displayIsoDate("2026-11-20")).toBe("20/11/2026");
    expect(displayIsoDate("")).toBe("");
  });

  it("formats date and 24h time with latin digits", () => {
    const value = new Date(2026, 11, 2, 23, 41);
    expect(formatDateTime(value)).toBe("02/12/2026 23:41");
    expect(formatTime(value)).toBe("23:41");
  });

  it("returns a dash for missing or invalid values", () => {
    expect(formatDate(null)).toBe("—");
    expect(formatDateTime("not a date")).toBe("—");
  });
});
