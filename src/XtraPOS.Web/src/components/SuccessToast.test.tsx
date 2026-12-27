import { act, cleanup, render, screen } from "@testing-library/react";
import { afterEach, expect, it, vi } from "vitest";
import { SUCCESS_TOAST_MS, SuccessToast } from "./SuccessToast";

afterEach(() => { cleanup(); vi.useRealTimers(); });

it("closes itself, and a new save restarts the time", () => {
  vi.useFakeTimers();
  const onClose = vi.fn();
  const { rerender } = render(<SuccessToast notice={{ id: 1, title: "تم الحفظ" }} onClose={onClose} />);
  expect(screen.getByRole("status").textContent).toBe("تم الحفظ");
  act(() => { vi.advanceTimersByTime(SUCCESS_TOAST_MS - 100); });
  rerender(<SuccessToast notice={{ id: 2, title: "تم الحفظ" }} onClose={onClose} />);
  act(() => { vi.advanceTimersByTime(SUCCESS_TOAST_MS - 100); });
  expect(onClose).not.toHaveBeenCalled();
  act(() => { vi.advanceTimersByTime(100); });
  expect(onClose).toHaveBeenCalledTimes(1);
});
