import { cleanup, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { ApplicationRoot } from "../ApplicationRoot";
import type { CurrentUser } from "../types/setup";
import { resetConnectionForTests } from "./connection";
import { rememberOnlineLogin, saveSignedIn } from "./offlineLogin";
import { resetOutboxForTests } from "./outbox";
import { setOfflineStoreForTests } from "./store";

const device = {
  deviceId: "11111111-1111-1111-1111-111111111111",
  businessId: "22222222-2222-2222-2222-222222222222",
  branchId: "33333333-3333-3333-3333-333333333333",
  stationId: "44444444-4444-4444-4444-444444444444",
  deviceName: "حاسوب 3",
  deviceType: "POS",
  deviceToken: "device-token",
  registeredAt: "2026-12-01T00:00:00",
  businessName: "منشأة الشربل",
  branchName: "الفرع الرئيسي",
  branchType: "Retail",
  stationName: "حاسوب 3",
  stationNumber: 3,
  follower: true,
};
const user: CurrentUser = {
  userId: "u1", username: "ahmad", displayName: "أحمد التابع", roles: [], permissions: [],
  businessName: "منشأة الشربل", branchName: "الفرع الرئيسي", stationName: "حاسوب 3", deviceName: "حاسوب 3",
};

beforeEach(() => {
  setOfflineStoreForTests();
  resetOutboxForTests();
  resetConnectionForTests(true);
  localStorage.setItem("xtrapos.centralHost.device", JSON.stringify(device));
  // لا إنترنت: كل طلب يفشل.
  vi.stubGlobal("fetch", vi.fn(async () => { throw new TypeError("Failed to fetch"); }));
});
afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  localStorage.clear();
});

describe("follower computer without internet", () => {
  it("reopens with the signed-in user and shows that it works from the saved data", async () => {
    await rememberOnlineLogin(device.deviceId, "ahmad", "secret", user, new Date());
    await saveSignedIn(device.deviceId, "u1");

    render(<ApplicationRoot development={false} pathname="/" />);

    expect((await screen.findAllByText("أحمد التابع")).length).toBeGreaterThan(0);
    expect((await screen.findByText(/دون اتصال — يعمل من المحفوظ/)).parentElement?.getAttribute("role")).toBe("status");
    expect(screen.queryByText("جاري تشغيل البرنامج على هذا الجهاز…")).toBeNull();
    // تحميل الشاشة في الخلفية دون اتصال لا يُظهر نافذة «تحتاج اتصالاً».
    expect(screen.queryByRole("alertdialog")).toBeNull();
  });

  it("signs in offline a user who signed in online on this device before, and explains for anyone else", async () => {
    await rememberOnlineLogin(device.deviceId, "ahmad", "secret", user, new Date());
    const typing = userEvent.setup();
    render(<ApplicationRoot development={false} pathname="/" />);

    const username = await screen.findByLabelText(/اسم المستخدم|رقم الموظف/);
    await typing.type(username, "sami");
    await typing.type(screen.getByLabelText(/كلمة المرور/), "secret");
    await typing.click(screen.getByRole("button", { name: /دخول/ }));
    expect(await screen.findByText(/أول دخول يحتاج اتصالاً/)).toBeTruthy();

    await typing.clear(screen.getByLabelText(/اسم المستخدم|رقم الموظف/));
    await typing.type(screen.getByLabelText(/اسم المستخدم|رقم الموظف/), "ahmad");
    await typing.clear(screen.getByLabelText(/كلمة المرور/));
    await typing.type(screen.getByLabelText(/كلمة المرور/), "secret");
    await typing.click(screen.getByRole("button", { name: /دخول/ }));
    expect((await screen.findAllByText("أحمد التابع")).length).toBeGreaterThan(0);
  });
});
