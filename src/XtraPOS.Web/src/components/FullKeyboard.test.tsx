import { act, cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { FullKeyboard } from "./FullKeyboard";

afterEach(() => {
  cleanup();
  vi.useRealTimers();
});

function setup(onEnter = () => undefined) {
  render(<><input aria-label="خانة" /><FullKeyboard withPad={false} onEnter={onEnter} /></>);
  const field = screen.getByLabelText("خانة") as HTMLInputElement;
  field.focus();
  return field;
}
const press = (name: string) => fireEvent.click(screen.getByRole("button", { name }));

describe("FullKeyboard", () => {
  it("يكتب الحروف كلها ومنها ط و ذ، و Shift لحرف واحد", () => {
    const field = setup();
    for (const key of ["ط", "ذ", "Shift", "أ", "ب", "مسافة", "لا", "⌫"]) press(key);
    expect(field.value).toBe("طذأب ل");
  });

  it("يبدل إلى الإنجليزية ويثبّت Shift بضغطتين", () => {
    const field = setup();
    for (const key of ["اللغة", "a", "Shift", "Shift", "B", "C", "Shift", "d"]) press(key);
    expect(field.value).toBe("aBCd");
  });

  it("الضغط المطوّل يكتب الرقم الذي في الزاوية فقط", () => {
    vi.useFakeTimers();
    const field = setup();
    const key = screen.getByRole("button", { name: "غ" });
    fireEvent.pointerDown(key);
    act(() => { vi.advanceTimersByTime(500); });
    fireEvent.pointerUp(key);
    fireEvent.click(key);
    expect(field.value).toBe("6");
    fireEvent.click(key);
    expect(field.value).toBe("6غ");
  });

  it("الرموز والمؤشر والإدخال", () => {
    const onEnter = vi.fn();
    const field = setup(onEnter);
    for (const key of ["رموز", "7", "%", "تحريك المؤشر للخلف", "@", "Enter"]) press(key);
    expect(field.value).toBe("7@%");
    expect(onEnter).toHaveBeenCalledOnce();
  });
});
