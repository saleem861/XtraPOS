import { act, cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { customerDisplayChannel } from "../customerDisplay/customerDisplay";
import type { DeviceSession } from "../types/setup";
import { LoginScreen, updateStageText } from "./LoginScreen";

const session = {
  deviceId: "device",
  businessId: "business",
  branchId: "branch",
  stationId: "station",
  deviceName: "صندوق",
  deviceType: "POS",
  deviceToken: "token",
  registeredAt: "2026-11-20T00:00:00Z",
  businessName: "المحل",
  branchName: "الفرع",
  branchType: "Retail",
  stationName: "الصندوق",
  stationNumber: 1,
} as DeviceSession;

describe("login update button", () => {
  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
  });

  it("offers another shop by WhatsApp on a follower of any shop", async () => {
    vi.stubGlobal("fetch", vi.fn(async (input: string) => String(input).startsWith("/api/cloud/status")
      ? new Response(JSON.stringify({ available: true }))
      : new Response("null", { status: 404 })));
    render(<LoginScreen session={{ ...session, follower: true } as DeviceSession} pending={false} error="" onSubmit={() => undefined} />);
    expect((await screen.findByRole("link", { name: /شركة أخرى برسالة واتساب/ })).getAttribute("href")).toBe("/start");
  });

  it("names each updater stage", () => {
    expect(updateStageText("Downloading", "20261121-000042")).toBe("جاري تنزيل النسخة 20261121-000042");
    expect(updateStageText("RollingBack", "")).toBe("فشل التحديث، جاري إرجاع النسخة السابقة");
  });

  it("closes the customer display as soon as the update is requested", async () => {
    vi.stubGlobal("fetch", vi.fn(() => new Promise(() => undefined)));
    const heard = vi.fn();
    const display = new BroadcastChannel(customerDisplayChannel);
    display.onmessage = (event) => heard(event.data);
    render(<LoginScreen session={session} pending={false} error="" onSubmit={() => undefined} />);
    fireEvent.click(screen.getByRole("button", { name: "تحديث التطبيق" }));
    await waitFor(() => expect(heard).toHaveBeenCalledWith({ type: "close", reload: false }));
    display.close();
  });

  it("shows the updater failure reason instead of waiting", async () => {
    vi.stubGlobal("fetch", vi.fn((url: string) => {
      if (url === "/api/local-update") {
        return Promise.resolve({ ok: true, json: async () => ({ mode: "updater", requestId: "r1" }) });
      }
      return Promise.resolve({
        ok: true,
        json: async () => ({
          installed: "20261120-224712",
          updaterAlive: true,
          status: { requestId: "r1", state: "Failed", stage: "Done", detail: "rolled back: no files copied", from: "20261120-224712", to: "20261121-000042", at: "" },
        }),
      });
    }));

    render(<LoginScreen session={session} pending={false} error="" onSubmit={() => undefined} />);
    fireEvent.click(screen.getByRole("button", { name: "تحديث التطبيق" }));
    expect(await screen.findByText(/فشل التحديث وبقيت النسخة السابقة تعمل/, undefined, { timeout: 5000 })).toBeTruthy();
    expect(screen.getByText(/rolled back: no files copied/)).toBeTruthy();
  }, 10000);

  it("says when the installed version is already the latest", async () => {
    vi.stubGlobal("fetch", vi.fn((url: string) => {
      if (url === "/api/local-update") {
        return Promise.resolve({ ok: true, json: async () => ({ mode: "updater", requestId: "r2" }) });
      }
      return Promise.resolve({
        ok: true,
        json: async () => ({
          installed: "20261121-000042",
          updaterAlive: true,
          status: { requestId: "r2", state: "UpToDate", stage: "Done", detail: "", from: "20261121-000042", to: "20261121-000042", at: "" },
        }),
      });
    }));

    render(<LoginScreen session={session} pending={false} error="" onSubmit={() => undefined} />);
    fireEvent.click(screen.getByRole("button", { name: "تحديث التطبيق" }));
    const result = await screen.findByText("التطبيق محدّث إلى آخر نسخة (20261121-000042).", undefined, { timeout: 5000 });
    expect(result.className).toContain("is-ok");
    expect(result.compareDocumentPosition(screen.getByRole("button", { name: "تسجيل الدخول" })) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  }, 10000);

  it("fills the ring by updater stage instead of counting down from 300", async () => {
    vi.stubGlobal("fetch", vi.fn((url: string) => {
      if (url === "/api/local-update") {
        return Promise.resolve({ ok: true, json: async () => ({ mode: "updater", requestId: "r3" }) });
      }
      return Promise.resolve({
        ok: true,
        json: async () => ({
          installed: "20261121-001534",
          updaterAlive: true,
          status: { requestId: "r3", state: "Running", stage: "Backup", detail: "", from: "20261121-001534", to: "20261121-003412", at: "" },
        }),
      });
    }));

    render(<LoginScreen session={session} pending={false} error="" onSubmit={() => undefined} />);
    fireEvent.click(screen.getByRole("button", { name: "تحديث التطبيق" }));
    expect(await screen.findByText("3 من 6", undefined, { timeout: 5000 })).toBeTruthy();
    expect(screen.getByText("جاري حفظ نسخة احتياطية")).toBeTruthy();
    expect(screen.queryByText("300")).toBeNull();
  }, 10000);

  it("waits for a sleeping updater instead of falling back to the old countdown", async () => {
    vi.stubGlobal("fetch", vi.fn((url: string) => {
      if (url === "/api/local-update") {
        return Promise.resolve({ ok: true, json: async () => ({ mode: "updater", requestId: "r4", updaterAlive: false }) });
      }
      return Promise.resolve({ ok: true, json: async () => ({ installed: "20261122-224755", updaterAlive: false, status: null }) });
    }));

    render(<LoginScreen session={session} pending={false} error="" onSubmit={() => undefined} />);
    fireEvent.click(screen.getByRole("button", { name: "تحديث التطبيق" }));
    expect(await screen.findByText("بانتظار برنامج التحديث (يبدأ خلال دقيقة)")).toBeTruthy();
    expect(screen.getByText("0 من 6")).toBeTruthy();
    expect(screen.queryByText("90")).toBeNull();
    expect(vi.mocked(fetch).mock.calls.some(([url]) => url === "/health")).toBe(false);
  });

  it("says the updater is not running when it does not pick the request up in two minutes", async () => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout", "setInterval", "clearInterval", "Date"] });
    try {
      vi.stubGlobal("fetch", vi.fn((url: string) => {
        if (url === "/api/local-update") {
          return Promise.resolve({ ok: true, json: async () => ({ mode: "updater", requestId: "r5", updaterAlive: false }) });
        }
        return Promise.resolve({ ok: true, json: async () => ({ installed: "20261122-224755", updaterAlive: false, status: null }) });
      }));

      render(<LoginScreen session={session} pending={false} error="" onSubmit={() => undefined} />);
      fireEvent.click(screen.getByRole("button", { name: "تحديث التطبيق" }));
      await act(async () => { await Promise.resolve(); });
      expect(screen.getByText("بانتظار برنامج التحديث (يبدأ خلال دقيقة)")).toBeTruthy();
      await act(async () => { await vi.advanceTimersByTimeAsync(124_000); });
      expect(screen.getByText(/برنامج التحديث لا يعمل على هذا الجهاز/)).toBeTruthy();
      expect(screen.getByRole("button", { name: "تحديث التطبيق" }).hasAttribute("disabled")).toBe(false);
    } finally {
      vi.useRealTimers();
    }
  });
});

describe("login autofill", () => {
  afterEach(() => cleanup());

  it("marks the employee number and password for browser autofill", () => {
    const { container } = render(<LoginScreen session={session} pending={false} error="" onSubmit={() => undefined} />);
    const username = container.querySelector("#login-username") as HTMLInputElement;
    const password = container.querySelector("#login-password") as HTMLInputElement;
    expect(username.name).toBe("username");
    expect(username.getAttribute("autocomplete")).toBe("username");
    expect(password.name).toBe("password");
    expect(password.getAttribute("autocomplete")).toBe("current-password");
    expect(username.form).toBe(password.form);
  });
});

describe("login employee number list", () => {
  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
  });

  it("suggests employee numbers with names and fills the chosen number", async () => {
    vi.stubGlobal("fetch", vi.fn((url: string) => {
      if (url === "/api/auth/login-employees") {
        return Promise.resolve({
          ok: true,
          json: async () => [
            { number: "12", name: "طارق دعاس" },
            { number: "120", name: "أحمد" },
            { number: "3", name: "عبدالله ريان" },
          ],
        });
      }
      return Promise.resolve({ ok: false, json: async () => ({}) });
    }));

    render(<LoginScreen session={session} pending={false} error="" onSubmit={() => undefined} />);
    const field = screen.getByLabelText("رقم الموظف") as HTMLInputElement;
    await act(async () => { await Promise.resolve(); });
    fireEvent.change(field, { target: { value: "12" } });
    const options = await screen.findAllByRole("option");
    expect(options.map((option) => option.textContent)).toEqual(["12طارق دعاس", "120أحمد"]);
    fireEvent.keyDown(field, { key: "ArrowDown" });
    fireEvent.keyDown(field, { key: "ArrowDown" });
    fireEvent.keyDown(field, { key: "Enter" });
    expect(field.value).toBe("120");
    expect(screen.queryAllByRole("option")).toHaveLength(0);
    expect(screen.getByText("أحمد")).toBeTruthy();
  });
});

describe("wide login screen", () => {
  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
  });

  it("keeps the number pad, hides only the letters, and types without touching a field first", () => {
    vi.stubGlobal("matchMedia", vi.fn(() => ({ matches: true, addEventListener: vi.fn(), removeEventListener: vi.fn() })));
    vi.stubGlobal("fetch", vi.fn(async () => new Response("null", { status: 404 })));
    const onSubmit = vi.fn();
    render(<LoginScreen session={session} pending={false} error="" onSubmit={onSubmit} />);
    const tap = (name: string) => {
      const key = screen.getByRole("button", { name });
      fireEvent.pointerDown(key);
      fireEvent.click(key);
    };
    tap("مفتاح 7");
    tap("إدخال");
    expect(document.activeElement?.id).toBe("login-password");
    tap("مفتاح 5");
    fireEvent.click(screen.getByRole("button", { name: "إخفاء لوحة المفاتيح" }));
    expect(screen.queryByLabelText("لوحة المفاتيح")).toBeNull();
    tap("إدخال");
    expect(onSubmit).toHaveBeenCalledWith("7", "5");
    fireEvent.click(screen.getByRole("button", { name: "إظهار لوحة المفاتيح" }));
    expect(screen.getByLabelText("لوحة المفاتيح")).toBeTruthy();
  });
});
