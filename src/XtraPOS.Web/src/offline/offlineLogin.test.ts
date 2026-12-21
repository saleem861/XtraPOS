import { beforeEach, describe, expect, it } from "vitest";
import type { CurrentUser } from "../types/setup";
import { confirmUserOnline, forgetOfflineLogin, offlineLogin, offlineLoginMessage, rememberOnlineLogin, saveSignedIn, signedInOffline } from "./offlineLogin";
import { setOfflineStoreForTests } from "./store";

const user: CurrentUser = {
  userId: "u1", username: "Ahmad", displayName: "أحمد", roles: [], permissions: ["Sales.Create"],
  businessName: "شركة", branchName: "فرع", stationName: "نقطة", deviceName: "حاسوب 1",
};
const day = 86_400_000;
const start = new Date("2026-12-21T09:00:00Z");
const later = (days: number) => new Date(start.getTime() + days * day);

beforeEach(() => { setOfflineStoreForTests(); });

describe("offline login", () => {
  it("lets a user who signed in online on this device sign in offline, by username or employee number", async () => {
    await rememberOnlineLogin("d1", "1007", "secret", user, start);
    expect(await offlineLogin("d1", "1007", "secret", later(1))).toEqual({ outcome: "ok", user });
    expect(await offlineLogin("d1", " ahmad ", "secret", later(1))).toEqual({ outcome: "ok", user });
    expect(await offlineLogin("d1", "ahmad", "wrong", later(1))).toEqual({ outcome: "wrongPassword" });
  });

  it("refuses users never seen online on this device, and other devices", async () => {
    await rememberOnlineLogin("d1", "ahmad", "secret", user, start);
    expect(await offlineLogin("d1", "sami", "secret", later(1))).toEqual({ outcome: "unknown" });
    expect(await offlineLogin("d2", "ahmad", "secret", later(1))).toEqual({ outcome: "unknown" });
    expect(offlineLoginMessage({ outcome: "unknown" })).toContain("أول دخول يحتاج اتصالاً");
  });

  it("expires after 7 days without the centre, and is renewed when the centre confirms the user", async () => {
    await rememberOnlineLogin("d1", "ahmad", "secret", user, start);
    expect(await offlineLogin("d1", "ahmad", "secret", later(8))).toEqual({ outcome: "expired" });
    await confirmUserOnline("d1", { ...user, permissions: [] }, later(6));
    expect(await offlineLogin("d1", "ahmad", "secret", later(8))).toEqual({ outcome: "ok", user: { ...user, permissions: [] } });
  });

  it("forgets a user the centre refused", async () => {
    await rememberOnlineLogin("d1", "ahmad", "secret", user, start);
    await forgetOfflineLogin("d1", "AHMAD");
    expect(await offlineLogin("d1", "ahmad", "secret", later(1))).toEqual({ outcome: "unknown" });
  });

  it("reopens with the signed-in user until logout", async () => {
    await rememberOnlineLogin("d1", "ahmad", "secret", user, start);
    await saveSignedIn("d1", "u1");
    expect(await signedInOffline("d1", later(2))).toEqual(user);
    expect(await signedInOffline("d1", later(9))).toBeNull();
    await saveSignedIn("d1", null);
    expect(await signedInOffline("d1", later(2))).toBeNull();
  });
});
