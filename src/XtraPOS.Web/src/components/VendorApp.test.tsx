import { cleanup, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { VendorApp } from "./VendorApp";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

function reply(status: number, body?: unknown) {
  return Promise.resolve(
    new Response(body === undefined ? null : JSON.stringify(body), {
      status,
      headers: { "Content-Type": "application/json" },
    }),
  );
}

const license = {
  licenseId: "11111111-1111-1111-1111-111111111111",
  companyName: "شركة الوحدة",
  kind: "Central",
  status: "Unused",
  codeHint: "…7K",
  maxBranches: 3,
  maxDevices: 10,
  usedBranches: 0,
  usedDevices: 0,
  expiresAt: null,
  note: null,
  centralServer: "sql.example.test",
  centralPort: 1433,
  centralDatabase: "Wahda_Central",
  createdAt: "2026-12-01T10:00:00Z",
  activatedAt: null,
};

describe("VendorApp", () => {
  it("goes back from a form to the licenses, and from the licenses to the app", async () => {
    vi.stubGlobal("fetch", vi.fn((input: RequestInfo | URL) => (
      String(input) === "/api/vendor/me" ? reply(200, { username: "saleem" }) : reply(200, [license])
    )));
    const navigate = vi.fn();
    render(<VendorApp navigate={navigate} />);

    await userEvent.click(await screen.findByRole("button", { name: "ترخيص جديد" }));
    await userEvent.click(screen.getByRole("button", { name: "رجوع" }));
    expect(await screen.findByText("شركة الوحدة")).toBeTruthy();
    expect(navigate).not.toHaveBeenCalled();

    await userEvent.click(screen.getByRole("button", { name: "رجوع" }));
    expect(navigate).toHaveBeenCalledWith("/");
  });

  it("offers the way back on the sign-in page too", async () => {
    vi.stubGlobal("fetch", vi.fn(() => reply(401, { message: "يرجى تسجيل دخول البائع." })));
    const navigate = vi.fn();
    render(<VendorApp navigate={navigate} />);
    await screen.findByRole("heading", { name: "دخول البائع" });
    await userEvent.click(screen.getByRole("button", { name: "رجوع" }));
    expect(navigate).toHaveBeenCalledWith("/");
  });

  it("asks the vendor to sign in, then lists licenses", async () => {
    let signedIn = false;
    const fetchMock = vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url === "/api/vendor/me") return signedIn ? reply(200, { username: "saleem" }) : reply(401, { message: "يرجى تسجيل دخول البائع." });
      if (url === "/api/vendor/login" && init?.method === "POST") {
        signedIn = true;
        return reply(200, { username: "saleem" });
      }
      if (url === "/api/vendor/licenses") return reply(200, [license]);
      return reply(404, { message: "?" });
    });
    vi.stubGlobal("fetch", fetchMock);

    render(<VendorApp />);
    expect(await screen.findByRole("heading", { name: "دخول البائع" })).toBeTruthy();

    await userEvent.type(screen.getByLabelText("اسم المستخدم"), "saleem");
    await userEvent.type(screen.getByLabelText("كلمة المرور"), "a-long-password");
    await userEvent.click(screen.getByRole("button", { name: "دخول" }));

    expect(await screen.findByText("شركة الوحدة")).toBeTruthy();
    expect(screen.getByText("لم يُفعّل")).toBeTruthy();
    expect(screen.getByText("0 / 3")).toBeTruthy();
  });

  it("issues a standalone license and shows its code once", async () => {
    let issuedBody: Record<string, unknown> | null = null;
    const fetchMock = vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url === "/api/vendor/me") return reply(200, { username: "saleem" });
      if (url === "/api/vendor/licenses" && init?.method === "POST") {
        issuedBody = JSON.parse(String(init.body)) as Record<string, unknown>;
        return reply(200, { licenseId: license.licenseId, code: "XL-ABCD-EFGH-JK", whatsAppText: "رمز" });
      }
      if (url === "/api/vendor/licenses") return reply(200, []);
      return reply(404, { message: "?" });
    });
    vi.stubGlobal("fetch", fetchMock);

    render(<VendorApp />);
    await userEvent.click(await screen.findByRole("button", { name: "ترخيص جديد" }));
    await userEvent.type(screen.getByLabelText("اسم الشركة"), "محل النور");
    await userEvent.click(screen.getByLabelText("مستقل (فرع واحد)"));
    expect(screen.queryByLabelText("اسم قاعدة المركز")).toBeNull();
    await userEvent.click(screen.getByRole("button", { name: "إصدار الترخيص" }));

    expect((await screen.findByTestId("license-code")).textContent).toBe("XL-ABCD-EFGH-JK");
    expect(issuedBody).toMatchObject({ companyName: "محل النور", kind: "Standalone", centralServer: null, centralPassword: null });

    await userEvent.click(screen.getByRole("button", { name: "تم" }));
    expect(await screen.findByText("لا تراخيص بعد.")).toBeTruthy();
    expect(screen.queryByText("XL-ABCD-EFGH-JK")).toBeNull();
  });

  it("requires the central database fields for a central license", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn((input: RequestInfo | URL) => (String(input) === "/api/vendor/me" ? reply(200, { username: "saleem" }) : reply(200, []))),
    );

    render(<VendorApp />);
    await userEvent.click(await screen.findByRole("button", { name: "ترخيص جديد" }));
    await userEvent.type(screen.getByLabelText("اسم الشركة"), "شركة الوحدة");

    const issue = screen.getByRole("button", { name: "إصدار الترخيص" }) as HTMLButtonElement;
    expect(issue.disabled).toBe(true);
    expect((screen.getByRole("button", { name: "اختبار الاتصال" }) as HTMLButtonElement).disabled).toBe(true);
  });

  it("shows and renews an activated company's join code (owner, 4 December)", async () => {
    const urls: string[] = [];
    vi.stubGlobal("fetch", vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      urls.push(`${init?.method ?? "GET"} ${url}`);
      if (url === "/api/vendor/me") return reply(200, { username: "saleem" });
      if (url === "/api/vendor/licenses") return reply(200, [{ ...license, activatedAt: "2026-12-01T10:00:00Z" }]);
      if (url.endsWith("/join-code/renew")) return reply(200, { companyName: "عالم المدخن", joinCode: "NEW-2222", renewed: true });
      if (url.endsWith("/join-code")) return reply(200, { companyName: "عالم المدخن", joinCode: "OLD-1111", renewed: false });
      return reply(404, { message: "?" });
    }));
    vi.spyOn(window, "confirm").mockReturnValue(true);
    render(<VendorApp />);
    await userEvent.click(await screen.findByRole("button", { name: "رمز الشركة" }));
    expect(await screen.findByText("OLD-1111")).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: "تجديد الرمز" }));
    expect(await screen.findByText("NEW-2222")).toBeTruthy();
    expect(urls).toContain(`POST /api/vendor/licenses/${license.licenseId}/join-code/renew`);
  });

  it("QR ربط جهاز: رابط ‎/?link=‎ لجهاز واحد مع العد التنازلي (المالك 14 ديسمبر)", async () => {
    const urls: string[] = [];
    const expiresAt = new Date(Date.now() + 10 * 60 * 1000).toISOString();
    vi.stubGlobal("fetch", vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      urls.push(`${init?.method ?? "GET"} ${url}`);
      if (url === "/api/vendor/me") return reply(200, { username: "saleem" });
      if (url === "/api/vendor/licenses") return reply(200, [{ ...license, status: "Active", activatedAt: "2026-12-01T10:00:00Z" }]);
      if (url.endsWith("/link-qr")) return reply(200, { companyName: "عالم المدخن", ticket: "XQ-abc123", expiresAt });
      return reply(404, { message: "?" });
    }));
    const writeText = vi.fn(() => Promise.resolve());
    Object.defineProperty(navigator, "clipboard", { value: { writeText }, configurable: true });
    render(<VendorApp />);
    await userEvent.click(await screen.findByRole("button", { name: "QR ربط جهاز" }));
    expect(await screen.findByText("ربط جهاز بشركة «عالم المدخن»")).toBeTruthy();
    expect(screen.getByText(/صالح لجهاز واحد، وينتهي بعد (10:00|9:5\d)/)).toBeTruthy();
    expect(urls).toContain(`POST /api/vendor/licenses/${license.licenseId}/link-qr`);
    await userEvent.click(screen.getByRole("button", { name: "نسخ الرابط" }));
    expect(writeText).toHaveBeenCalledWith(`${window.location.origin}/?link=XQ-abc123`);
    await screen.findByAltText("رمز QR لربط جهاز");
  });

  it("لا QR ربط لترخيص موقوف", async () => {
    vi.stubGlobal("fetch", vi.fn((input: RequestInfo | URL) => {
      const url = String(input);
      if (url === "/api/vendor/me") return reply(200, { username: "saleem" });
      if (url === "/api/vendor/licenses") return reply(200, [{ ...license, status: "Suspended", activatedAt: "2026-12-01T10:00:00Z" }]);
      return reply(404, { message: "?" });
    }));
    render(<VendorApp />);
    await screen.findByRole("button", { name: "استئناف" });
    expect(screen.queryByRole("button", { name: "QR ربط جهاز" })).toBeNull();
  });

  it("lists the company's registered devices so the vendor can confirm live points before signed enforcement", async () => {
    vi.stubGlobal("fetch", vi.fn((input: RequestInfo | URL) => {
      const url = String(input);
      if (url === "/api/vendor/me") return reply(200, { username: "saleem" });
      if (url === "/api/vendor/licenses") return reply(200, [{ ...license, activatedAt: "2026-12-01T10:00:00Z" }]);
      if (url.endsWith("/devices")) return reply(200, [
        { deviceId: "a", kind: "Computer", name: "OMEN", posNumber: 1, branchName: "OMEN", isActive: true, registeredAt: "2026-12-11T10:00:00Z", lastSeenAt: "2026-12-11T11:00:00Z", lastSeenIp: "1.2.3.4", fingerprintBound: true, duplicateFlaggedAt: null },
        { deviceId: "b", kind: "Computer", name: "Shop2", posNumber: 1, branchName: "Shop2", isActive: true, slotState: "Pending", registeredAt: "2026-12-11T10:00:00Z", lastSeenAt: null, lastSeenIp: null, fingerprintBound: false, duplicateFlaggedAt: null },
      ]);
      return reply(404, { message: "?" });
    }));
    render(<VendorApp />);
    await userEvent.click(await screen.findByRole("button", { name: "الأجهزة" }));
    const table = await screen.findByRole("table", { name: `أجهزة ${license.companyName}` });
    expect(table.textContent).toContain("OMEN");
    expect(table.textContent).toContain("لم يكتمل إعداده (لا يُحسب)");
    expect(table.textContent).toContain("مربوطة");
    expect(table.textContent).toContain("غير مربوطة");
    expect(table.textContent).toContain("لم يتصل");
    await userEvent.click(screen.getByRole("button", { name: "الأجهزة" }));
    expect(screen.queryByRole("table", { name: `أجهزة ${license.companyName}` })).toBeNull();
  });
});
