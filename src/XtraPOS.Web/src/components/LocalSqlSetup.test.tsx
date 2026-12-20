import { act, cleanup, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { finishedCheckMs, LocalSqlSetup } from "./LocalSqlSetup";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.useRealTimers();
});

describe("LocalSqlSetup", () => {
  it("asks for the Microsoft license, then asks the local service to install SQL Server", async () => {
    const fetchMock = vi.fn((_input: RequestInfo | URL, _init?: RequestInit) => Promise.resolve(new Response("{}", { status: 202 })));
    vi.stubGlobal("fetch", fetchMock);
    render(<LocalSqlSetup install={{ state: "idle" }} onUpdateService={() => undefined} />);

    const install = screen.getByRole("button", { name: "تثبيت SQL Server على هذا الجهاز" }) as HTMLButtonElement;
    expect(install.disabled).toBe(true);
    await userEvent.click(screen.getByRole("checkbox"));
    await userEvent.click(install);

    expect(fetchMock).toHaveBeenCalledTimes(1);
    const [url, init] = fetchMock.mock.calls[0];
    expect(String(url)).toBe("http://127.0.0.1:47331/sql/install");
    expect(init?.method).toBe("POST");
    expect((init?.headers as Record<string, string>)["Content-Type"]).toBe("application/json");
  });

  it("shows progress while the service downloads or installs", () => {
    render(<LocalSqlSetup install={{ state: "installing", message: "جاري تثبيت SQL Server على هذا الجهاز…" }} onUpdateService={() => undefined} />);
    expect(screen.getByText("جاري تثبيت SQL Server على هذا الجهاز…")).toBeTruthy();
    expect(screen.queryByRole("button", { name: "تثبيت SQL Server على هذا الجهاز" })).toBeNull();
  });

  it("shows the real step and percent sent by the service", () => {
    render(<LocalSqlSetup install={{ state: "downloading", message: "الخطوة 2 من 4: تنزيل SQL Server من Microsoft (120 من 270 ميغابايت)…", percent: 27, step: 2, steps: 4 }} onUpdateService={() => undefined} />);
    const bar = screen.getByRole("progressbar");
    expect(bar.getAttribute("aria-valuenow")).toBe("27");
    expect(screen.getByText("27%")).toBeTruthy();
    expect(screen.getByText(/الخطوة 2 من 4/)).toBeTruthy();
  });

  it("does not offer to install again once the service reports it done, and explains if SQL Server stays unreachable", () => {
    vi.useFakeTimers();
    render(<LocalSqlSetup install={{ state: "done", message: "تم تثبيت SQL Server على هذا الجهاز.", percent: 100 }} onUpdateService={() => undefined} />);
    expect(screen.getByText(/جاري التحقق من تشغيله/)).toBeTruthy();
    expect(screen.queryByRole("button")).toBeNull();

    act(() => { vi.advanceTimersByTime(finishedCheckMs + 1); });
    expect(screen.getByRole("alert").textContent).toContain("أعد تشغيل الحاسوب");
    expect(screen.getByRole("button", { name: "إعادة محاولة تثبيت SQL Server" })).toBeTruthy();
  });

  it("offers a retry with the reason after a failure", () => {
    render(<LocalSqlSetup install={{ state: "failed", message: "فشل تثبيت SQL Server (الرمز 1)." }} onUpdateService={() => undefined} />);
    expect(screen.getByText("فشل تثبيت SQL Server (الرمز 1).")).toBeTruthy();
    expect(screen.getByRole("button", { name: "إعادة محاولة تثبيت SQL Server" })).toBeTruthy();
  });

  it("asks to update an old service that cannot install SQL Server", async () => {
    vi.stubGlobal("fetch", vi.fn(() => Promise.resolve(new Response("", { status: 404 }))));
    const onUpdate = vi.fn();
    render(<LocalSqlSetup install={null} onUpdateService={onUpdate} />);
    await userEvent.click(screen.getByRole("checkbox"));
    await userEvent.click(screen.getByRole("button", { name: "تثبيت SQL Server على هذا الجهاز" }));
    await userEvent.click(await screen.findByRole("button", { name: "تحديث خدمة VellPOS" }));
    expect(onUpdate).toHaveBeenCalled();
  });
});
