import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { resetPhoneUi } from "../centralHost/mobile";
import { curtainOpens, FloatingFilters, nextBarOffset } from "./FloatingFilters";

function setup(onSubmit = vi.fn()) {
  render(
    <div data-testid="list">
      <FloatingFilters head={<input aria-label="التاجر" />} active={false} resetKey="a" onSubmit={onSubmit}>
        <button type="submit">عرض</button>
      </FloatingFilters>
      <p>قيد</p>
    </div>,
  );
  const list = screen.getByTestId("list");
  const bar = list.querySelector("form")!;
  Object.defineProperty(list, "scrollHeight", { value: 5000 });
  Object.defineProperty(list, "clientHeight", { value: 600 });
  Object.defineProperty(bar, "offsetHeight", { value: 120 });
  Object.defineProperty(bar.querySelector(".floating-filters-fields")!, "offsetHeight", { value: 300 });
  const scrollTo = (top: number) => { list.scrollTop = top; fireEvent.scroll(list); };
  return { bar, scrollTo, onSubmit, handle: screen.getByRole("button", { name: /فلاتر/ }) };
}

describe("FloatingFilters", () => {
  beforeEach(() => resetPhoneUi(true));
  afterEach(() => { cleanup(); resetPhoneUi(); });

  it("moves the bar with the finger and never past its height or the list start", () => {
    expect(nextBarOffset(0, 50, 120, 50)).toBe(50);
    expect(nextBarOffset(100, 80, 120, 900)).toBe(120);
    expect(nextBarOffset(120, -30, 120, 870)).toBe(90);
    expect(nextBarOffset(120, -10, 120, 20)).toBe(20);
  });

  it("decides the curtain by flick speed, then by distance", () => {
    expect(curtainOpens(false, 0.1, 1)).toBe(true);
    expect(curtainOpens(true, 0.9, -1)).toBe(false);
    expect(curtainOpens(false, 0.3, 0)).toBe(true);
    expect(curtainOpens(true, 0.9, 0)).toBe(true);
  });

  it("hides with the results going up and floats back when they come down", () => {
    const { bar, scrollTo } = setup();
    scrollTo(400);
    expect(bar.style.transform).toBe("translateY(-120px)");
    scrollTo(250);
    expect(bar.style.transform).toBe("");
    expect(bar.hasAttribute("data-floating")).toBe(true);
    scrollTo(300);
    expect(bar.style.transform).toBe("translateY(-50px)");
    scrollTo(0);
    expect(bar.hasAttribute("data-floating")).toBe(false);
  });

  it("opens and folds by tap or drag, and folds when the results are scrolled", () => {
    const { bar, scrollTo, handle } = setup();
    fireEvent.click(handle);
    expect(handle.getAttribute("aria-expanded")).toBe("true");
    fireEvent.click(handle);
    expect(handle.getAttribute("aria-expanded")).toBe("false");

    fireEvent.pointerDown(handle, { clientY: 100 });
    fireEvent.pointerMove(handle, { clientY: 300 });
    expect(bar.classList.contains("is-dragging")).toBe(true);
    fireEvent.pointerUp(handle, { clientY: 300 });
    fireEvent.click(handle);
    expect(handle.getAttribute("aria-expanded")).toBe("true");

    fireEvent.pointerDown(screen.getByText("قيد"));
    scrollTo(200);
    expect(handle.getAttribute("aria-expanded")).toBe("false");
  });

  it("folds after «عرض»", () => {
    const { handle, onSubmit } = setup();
    fireEvent.click(handle);
    fireEvent.click(screen.getByRole("button", { name: "عرض" }));
    expect(onSubmit).toHaveBeenCalledOnce();
    expect(handle.getAttribute("aria-expanded")).toBe("false");
  });
});
