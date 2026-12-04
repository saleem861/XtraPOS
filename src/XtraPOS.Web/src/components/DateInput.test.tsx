import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { DateInput } from "./DateInput";

afterEach(cleanup);

describe("DateInput (dd/mm/yyyy, owner 4 December)", () => {
  it("shows dd/mm/yyyy on the frame and keeps the native yyyy-mm-dd value", () => {
    const change = vi.fn();
    render(<label>من تاريخ<DateInput value="2026-11-20" onChange={change} /></label>);
    const input = screen.getByLabelText("من تاريخ") as HTMLInputElement;
    expect(input.value).toBe("2026-11-20");
    expect(input.parentElement?.getAttribute("data-display")).toBe("20/11/2026");
    fireEvent.change(input, { target: { value: "2026-12-04" } });
    expect(change).toHaveBeenCalled();
  });

  it("shows a placeholder when empty", () => {
    render(<DateInput value="" aria-label="التاريخ" onChange={() => undefined} />);
    const frame = screen.getByLabelText("التاريخ").parentElement;
    expect(frame?.getAttribute("data-display")).toBe("dd/mm/yyyy");
    expect(frame?.getAttribute("data-empty")).toBe("true");
  });
});
