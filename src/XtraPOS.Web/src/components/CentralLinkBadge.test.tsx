import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen } from "@testing-library/react";
import { CentralLinkBadge, connectionLabel } from "./CentralLinkBadge";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe("connectionLabel", () => {
  it("names the server and the central database separately", () => {
    expect(connectionLabel({ central: "Connected", server: "Connected", local: false })).toEqual({ tone: "connected", text: "متصل بالسيرفر والمركز" });
    expect(connectionLabel({ central: "Connected", server: "Disconnected", local: false })).toEqual({ tone: "disconnected", text: "انقطع الاتصال بالسيرفر" });
    expect(connectionLabel({ central: "Disconnected", server: "Connected", local: false })).toEqual({ tone: "disconnected", text: "انقطع الاتصال بقاعدة المركز" });
    expect(connectionLabel({ central: "Disconnected", server: "Disconnected", local: false }).text).toBe("انقطع الاتصال بالسيرفر وقاعدة المركز");
    expect(connectionLabel({ central: "Connected", server: "Connected", local: true }).text).toBe("برنامج الفرع لا يستجيب");
  });
});

describe("CentralLinkBadge", () => {
  it("shows the server outage in red in the header", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => new Response(JSON.stringify({ state: "Connected", server: "Disconnected" }), { status: 200 })));
    render(<CentralLinkBadge />);
    const badge = await screen.findByText("انقطع الاتصال بالسيرفر");
    expect(badge.closest(".central-link")?.className).toContain("central-link-disconnected");
  });

  it("treats an older branch program without a server state as the central link only", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => new Response(JSON.stringify({ state: "Connected" }), { status: 200 })));
    render(<CentralLinkBadge />);
    expect(await screen.findByText("متصل بالسيرفر والمركز")).toBeTruthy();
  });
});
