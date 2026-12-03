import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { SetupLicenseDone } from "./SetupLicenseDone";

const toDataURL = vi.fn((_text: string, _options?: unknown) => Promise.resolve("data:image/png;base64,AA=="));
vi.mock("qrcode", () => ({ default: { toDataURL: (text: string, options?: unknown) => toDataURL(text, options) } }));

afterEach(() => {
  cleanup();
  toDataURL.mockClear();
  vi.unstubAllGlobals();
});

describe("SetupLicenseDone", () => {
  it("shows the company code and a QR join link after activation", async () => {
    const onContinue = vi.fn();
    render(
      <SetupLicenseDone
        license={{ state: "activated", companyName: "الوحدة", joinCode: "WAHDA-7K2Q" }}
        siteOrigin="https://app.vellpos.com"
        onContinue={onContinue}
      />,
    );

    expect(screen.getByText("اكتمل الإعداد وتم تفعيل الترخيص")).toBeTruthy();
    expect(screen.getByText("الوحدة")).toBeTruthy();
    expect(screen.getByTestId("setup-join-code").textContent).toBe("WAHDA-7K2Q");
    expect(await screen.findByAltText("QR رمز الشركة")).toBeTruthy();
    expect(toDataURL.mock.calls[0][0]).toBe("https://app.vellpos.com/?join=WAHDA-7K2Q");

    await userEvent.click(screen.getByRole("button", { name: "متابعة إلى نقطة البيع" }));
    expect(onContinue).toHaveBeenCalledTimes(1);
  });

  it("copies the company code", async () => {
    const writeText = vi.fn((_text: string) => Promise.resolve());
    Object.defineProperty(navigator, "clipboard", { value: { writeText }, configurable: true });
    render(
      <SetupLicenseDone license={{ state: "activated", joinCode: "WAHDA-7K2Q" }} siteOrigin="https://app.vellpos.com" onContinue={() => {}} />,
    );

    fireEvent.click(screen.getByRole("button", { name: "نسخ الرمز" }));
    expect(writeText).toHaveBeenCalledWith("WAHDA-7K2Q");
    expect(await screen.findByRole("button", { name: "نُسخ ✓" })).toBeTruthy();
  });

  it("explains how to finish when activation failed", async () => {
    const onContinue = vi.fn();
    render(
      <SetupLicenseDone
        license={{ state: "failed", message: "تعذر الوصول إلى موقع الترخيص." }}
        siteOrigin="https://app.vellpos.com"
        onContinue={onContinue}
      />,
    );

    expect(screen.getByRole("alert").textContent).toContain("لم يُفعَّل الترخيص بعد: تعذر الوصول إلى موقع الترخيص.");
    expect(screen.getByText(/الإعدادات ← ترخيص VellPOS/)).toBeTruthy();
    expect(screen.queryByTestId("setup-join-code")).toBeNull();
    expect(toDataURL).not.toHaveBeenCalled();

    await userEvent.click(screen.getByRole("button", { name: "متابعة إلى نقطة البيع" }));
    expect(onContinue).toHaveBeenCalledTimes(1);
  });
});
