import { cleanup, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { counterDatabaseName, FollowerBranchSetup, parsePointNumber } from "./FollowerBranchSetup";

type Call = { url: string; method: string; body: string; headers: Record<string, string> };

function reply(body: unknown, status = 200) {
  return Promise.resolve(new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } }));
}

const session = {
  deviceId: "11111111-1111-1111-1111-111111111111",
  businessId: "22222222-2222-2222-2222-222222222222",
  branchId: "33333333-3333-3333-3333-333333333333",
  stationId: "11111111-1111-1111-1111-111111111111",
  deviceName: "كاونتر 12",
  deviceType: "POS",
  deviceToken: "pc-token",
  registeredAt: "2026-12-12T10:00:00Z",
  businessName: "Smoker World",
  branchName: "Shop2",
  branchType: "Retail",
  stationName: "كاونتر 12",
  stationNumber: 12,
};

function stub(handler: (call: Call) => Promise<Response> | undefined) {
  const calls: Call[] = [];
  vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
    const call = {
      url: String(url),
      method: init?.method ?? "GET",
      body: String(init?.body ?? ""),
      headers: Object.fromEntries(new Headers(init?.headers).entries()),
    };
    calls.push(call);
    return handler(call) ?? reply({});
  }));
  return calls;
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const pairing = {
  pairingToken: "pair-1",
  nextPosNumber: 12,
  branches: [
    { branchId: "33333333-3333-3333-3333-333333333333", branchName: "Shop2", businessName: "Smoker World" },
    { branchId: "44444444-4444-4444-4444-444444444444", branchName: "Shop1P2", businessName: "Smoker World" },
  ],
};

describe("«فرع تابع»", () => {
  it("license code → manager → branch, point name and number → linked on central", async () => {
    const user = userEvent.setup();
    const calls = stub((call) => {
      if (call.url === "/api/central-host/company") return reply({ companyName: "Smoker World" });
      if (call.url === "/api/central-host/pairing") return reply(pairing);
      if (call.url === "/api/central-host/devices") return reply(session);
      return undefined;
    });
    const onRegistered = vi.fn();
    render(<FollowerBranchSetup onCancel={() => undefined} onRegistered={onRegistered} />);

    await user.click(screen.getByRole("button", { name: /رمز الترخيص/ }));
    await user.type(screen.getByLabelText("رمز الترخيص أو رمز الشركة"), "XJ-ABCD-EFGH");
    await user.click(screen.getByRole("button", { name: "متابعة" }));

    expect(await screen.findByText("Smoker World")).toBeTruthy();
    await user.type(screen.getByLabelText("اسم المدير"), "admin");
    await user.type(screen.getByLabelText("كلمة المرور"), "secret");
    await user.click(screen.getByRole("button", { name: "متابعة" }));

    await screen.findByText("Shop1P2");
    expect(screen.getAllByText("Shop2")).toHaveLength(1);
    expect((screen.getByLabelText("رقم النقطة") as HTMLInputElement).value).toBe("12");
    await user.click(screen.getByText("Shop2"));
    await user.clear(screen.getByLabelText("رقم النقطة"));
    await user.type(screen.getByLabelText("رقم النقطة"), "15");
    await user.clear(screen.getByLabelText("اسم النقطة"));
    await user.type(screen.getByLabelText("اسم النقطة"), "كاونتر الباب");
    await user.click(screen.getByRole("button", { name: "ربط الحاسوب" }));

    await vi.waitFor(() => expect(onRegistered).toHaveBeenCalled());
    const register = calls.find((call) => call.url === "/api/central-host/devices")!;
    expect(JSON.parse(register.body)).toMatchObject({
      pairingToken: "pair-1",
      branchId: "33333333-3333-3333-3333-333333333333",
      deviceName: "كاونتر الباب",
      platform: "windows",
      posNumber: 15,
    });
    expect(register.headers["x-company-join"]).toBe("XJ-ABCD-EFGH");
    expect(onRegistered.mock.calls[0][0]).toMatchObject({ follower: true, deviceToken: "pc-token" });
  });

  it("QR ربط جهاز: يبدأ من اختيار الفرع بلا رمز ولا مدير", async () => {
    const user = userEvent.setup();
    const calls = stub((call) => {
      if (call.url === "/api/central-host/pairing/link") return reply({ ...pairing, companyName: "Smoker World" });
      if (call.url === "/api/central-host/devices") return reply(session);
      return undefined;
    });
    const onRegistered = vi.fn();
    render(<FollowerBranchSetup linkTicket="XQ-ticket-1234567890abcdef" onCancel={() => undefined} onRegistered={onRegistered} />);

    await screen.findByText("Shop1P2");
    expect(document.querySelector(".follower-company")?.textContent).toBe("Smoker World");
    expect(screen.queryByLabelText("اسم المدير")).toBeNull();
    await user.click(screen.getByText("Shop2"));
    await user.click(screen.getByRole("button", { name: "ربط الحاسوب" }));

    await vi.waitFor(() => expect(onRegistered).toHaveBeenCalled());
    expect(calls.find((call) => call.url === "/api/central-host/pairing/link")!.headers["x-company-join"]).toBe("XQ-ticket-1234567890abcdef");
    const register = calls.find((call) => call.url === "/api/central-host/devices")!;
    expect(register.headers["x-company-join"]).toBe("XQ-ticket-1234567890abcdef");
    expect(JSON.parse(register.body)).toMatchObject({ pairingToken: "pair-1", posNumber: 12, deviceName: "كاونتر 12" });
  });

  it("بعد اختيار الفرع: سؤال نوع الربط، و«ربط بقاعدة البيانات» كما كان", async () => {
    const user = userEvent.setup();
    const calls = stub((call) => {
      if (call.url === "/api/central-host/pairing/link") return reply({ ...pairing, companyName: "Smoker World" });
      if (call.url === "/api/central-host/devices") return reply(session);
      return undefined;
    });
    const onRegistered = vi.fn();
    const onOwnDatabase = vi.fn();
    render(<FollowerBranchSetup linkTicket="XQ-ticket-1234567890abcdef" onCancel={() => undefined} onRegistered={onRegistered} onOwnDatabase={onOwnDatabase} />);

    await screen.findByText("Shop1P2");
    await user.click(screen.getByText("Shop2"));
    await user.click(screen.getByRole("button", { name: "متابعة" }));

    expect(screen.getByRole("button", { name: /إنشاء قاعدة بيانات خاصة \(جهاز مبيعات وفوترة\)/ })).toBeTruthy();
    expect(calls.some((call) => call.url === "/api/central-host/devices")).toBe(false);
    await user.click(screen.getByRole("button", { name: /ربط بقاعدة البيانات \(جرد واستطلاع فقط\)/ }));

    await vi.waitFor(() => expect(onRegistered).toHaveBeenCalled());
    expect(onOwnDatabase).not.toHaveBeenCalled();
    expect(JSON.parse(calls.find((call) => call.url === "/api/central-host/devices")!.body)).toMatchObject({ posNumber: 12 });
  });

  it("«إنشاء قاعدة بيانات خاصة» يفتح خطوة قاعدة هذا الحاسوب باسم مقترح", async () => {
    const user = userEvent.setup();
    stub((call) => {
      if (call.url === "/api/central-host/pairing/link") return reply({ ...pairing, companyName: "Smoker World" });
      return undefined;
    });
    render(<FollowerBranchSetup linkTicket="XQ-ticket-1234567890abcdef" onCancel={() => undefined} onRegistered={vi.fn()} onOwnDatabase={vi.fn()} />);

    await screen.findByText("Shop1P2");
    await user.click(screen.getByText("Shop2"));
    await user.click(screen.getByRole("button", { name: "متابعة" }));
    await user.click(screen.getByRole("button", { name: /إنشاء قاعدة بيانات خاصة/ }));

    expect((screen.getByLabelText("اسم قاعدة البيانات") as HTMLInputElement).value).toBe("XtraPOS_Point12");
    expect(screen.getByRole("button", { name: "إنشاء القاعدة والربط" })).toBeTruthy();
  });

  it("QR مستعمل أو منتهٍ: رسالة واضحة وزر الربط برمز الشركة", async () => {
    stub((call) => {
      if (call.url === "/api/central-host/pairing/link") return reply({ message: "انتهت صلاحية رمز QR أو استُعمل لجهاز آخر. اطلب رمزاً جديداً." }, 401);
      return undefined;
    });
    render(<FollowerBranchSetup linkTicket="XQ-ticket-1234567890abcdef" onCancel={() => undefined} onRegistered={() => undefined} />);

    expect(await screen.findByText(/استُعمل لجهاز آخر/)).toBeTruthy();
    expect(screen.getByRole("button", { name: "ربط برمز الشركة" })).toBeTruthy();
  });

  it("manual central sends the ticket instead of a company code", async () => {
    const user = userEvent.setup();
    const calls = stub((call) => {
      if (call.url === "/api/central-host/company/manual") return reply({ companyName: "Smoker World", joinCode: "XT-ticket" });
      if (call.url === "/api/central-host/pairing") return reply(pairing);
      return undefined;
    });
    render(<FollowerBranchSetup onCancel={() => undefined} onRegistered={() => undefined} />);

    await user.click(screen.getByRole("button", { name: /إدخال المركز يدوياً/ }));
    await user.type(screen.getByLabelText("عنوان خادم المركز"), "69.30.235.148");
    await user.type(screen.getByLabelText("المنفذ"), "10173");
    await user.type(screen.getByLabelText("حساب SQL"), "sw");
    await user.type(screen.getByLabelText("كلمة مرور SQL"), "pw");
    await user.click(screen.getByRole("button", { name: "متابعة" }));

    await user.type(await screen.findByLabelText("اسم المدير"), "admin");
    await user.type(screen.getByLabelText("كلمة المرور"), "secret");
    await user.click(screen.getByRole("button", { name: "متابعة" }));
    await screen.findByText("Shop1P2");

    const manual = calls.find((call) => call.url === "/api/central-host/company/manual")!;
    expect(JSON.parse(manual.body)).toMatchObject({ server: "69.30.235.148", port: 10173, databaseName: "XtraPOS_Central", username: "sw" });
    expect(calls.find((call) => call.url === "/api/central-host/pairing")!.headers["x-company-join"]).toBe("XT-ticket");
  });

  it("a server message stays on the step", async () => {
    const user = userEvent.setup();
    stub((call) => call.url === "/api/central-host/company"
      ? reply({ message: "رمز الشركة غير صحيح أو جُدِّد. اطلب الرمز الحالي من مدير الشركة." }, 404)
      : undefined);
    render(<FollowerBranchSetup onCancel={() => undefined} onRegistered={() => undefined} />);
    await user.click(screen.getByRole("button", { name: /رمز الترخيص/ }));
    await user.type(screen.getByLabelText("رمز الترخيص أو رمز الشركة"), "XJ-AAAA-BBBB");
    await user.click(screen.getByRole("button", { name: "متابعة" }));
    expect((await screen.findByRole("alert")).textContent).toContain("رمز الشركة غير صحيح");
  });

  it("suggested counter database name", () => {
    expect(counterDatabaseName(12)).toBe("XtraPOS_Point12");
  });

  it("point number must be a positive whole number", () => {
    expect(parsePointNumber("12")).toBe(12);
    expect(parsePointNumber(" 7 ")).toBe(7);
    expect(parsePointNumber("0")).toBeNull();
    expect(parsePointNumber("-3")).toBeNull();
    expect(parsePointNumber("1.5")).toBeNull();
    expect(parsePointNumber("")).toBeNull();
  });
});
