import { fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { DrawerActionsMenu, drawerActionsFor } from "./DrawerActionsMenu";
import type { DeviceSession } from "../types/setup";

const session = { deviceId: "d", deviceToken: "t" } as unknown as DeviceSession;

afterEach(() => vi.restoreAllMocks());

describe("drawerActionsFor", () => {
  it("gives a regular user count, send and receive only", () => {
    expect(drawerActionsFor(["CashDrawer.Count", "CashDrawer.Transfer"])).toEqual(["count", "send", "receive"]);
  });

  it("gives managers and supervisors budget and expenses too", () => {
    expect(drawerActionsFor(["CashDrawer.Transfer", "CashDrawer.Budget", "CashDrawer.Expense"])).toEqual(["count", "send", "receive", "budget", "expense"]);
    expect(drawerActionsFor(["System.Administer"])).toEqual(["count", "send", "receive", "budget", "expense"]);
  });
});

describe("DrawerActionsMenu", () => {
  it("shows the cards and reports the chosen one", () => {
    vi.spyOn(globalThis, "fetch").mockResolvedValue(new Response(JSON.stringify({ incoming: [{}, {}] }), { status: 200 }));
    const onChoose = vi.fn();
    render(<DrawerActionsMenu session={session} permissions={["CashDrawer.Transfer"]} onChoose={onChoose} onClose={() => undefined} />);
    expect(screen.queryByText("ميزانية")).toBeNull();
    expect(screen.queryByText("نفقات")).toBeNull();
    fireEvent.click(screen.getByText("عد الجرار"));
    expect(onChoose).toHaveBeenCalledWith("count");
  });
});
