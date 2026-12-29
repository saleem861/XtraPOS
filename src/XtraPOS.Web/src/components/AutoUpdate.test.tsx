import { act, cleanup, render, screen } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { IDLE_MS } from "../pwa/autoUpdate";
import { refreshNavigation } from "../pwa/refreshPage";
import { AutoUpdate } from "./AutoUpdate";

const page = (file: string) => `<html><script src="/assets/${file}"></script><div id="root"></div></html>`;

class FakeSource {
  static CLOSED = 2;
  static last: FakeSource;
  static opened = 0;
  readyState = 1;
  onerror: (() => void) | null = null;
  private handlers = new Map<string, (event: MessageEvent) => void>();
  constructor() { FakeSource.last = this; FakeSource.opened += 1; }
  addEventListener(name: string, handler: (event: MessageEvent) => void) { this.handlers.set(name, handler); }
  close() { this.readyState = 2; }
  send(name: string, data = "1") { this.handlers.get(name)?.({ data } as MessageEvent); }
}

let published = "";
let answers: boolean[] = [];
let checks = 0;
let reload: ReturnType<typeof vi.fn<() => void>>;
const pass = (ms: number) => act(async () => { await vi.advanceTimersByTimeAsync(ms); });
const send = (name: string, data?: string) => act(async () => { FakeSource.last.send(name, data); await vi.advanceTimersByTimeAsync(10); });

beforeEach(() => {
  vi.useFakeTimers();
  if (!globalThis.CSS?.escape) vi.stubGlobal("CSS", { escape: (value: string) => value });
  vi.stubGlobal("EventSource", FakeSource);
  vi.stubGlobal("BroadcastChannel", undefined);
  published = page("app-new.js");
  answers = [];
  checks = 0;
  FakeSource.opened = 0;
  sessionStorage.clear();
  vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
    if (url === "/") { checks += 1; return new Response(published); }
    answers.push((JSON.parse(String(init?.body)) as { idle: boolean }).idle);
    return Response.json({ state: "hold" });
  }));
  reload = vi.fn<() => void>();
  vi.spyOn(refreshNavigation, "reload").mockImplementation(reload);
});

afterEach(() => {
  cleanup();
  vi.useRealTimers();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  window.history.replaceState(null, "", "/");
});

const ui = (screenName?: string, extra?: React.ReactNode) => <><section data-idle-screen={screenName} />{extra}<AutoUpdate enabled /></>;

describe("التحديث التلقائي", () => {
  it("asks once per connection, then moves to the new version when idle and returns to the sale screen", async () => {
    render(ui("pos"));
    await send("hello");
    expect(checks).toBe(1);
    expect(reload).not.toHaveBeenCalled();
    await pass(IDLE_MS + 15_000);
    expect(reload).toHaveBeenCalledOnce();
    expect(new URLSearchParams(window.location.search).get("screen")).toBe("home.pos");
    expect(checks).toBe(1);
  });

  it("does nothing, and never asks again, while the version is the same", async () => {
    published = "<div id=\"root\"></div><script src=\"/assets/x.js\"></script>";
    render(<><script src="/assets/x.js" />{ui("home")}</>);
    await send("hello");
    for (let beat = 0; beat < 40; beat += 1) { await send("beat"); await pass(25_000); }
    expect(checks).toBe(1);
    expect(FakeSource.opened).toBe(1);
    expect(reload).not.toHaveBeenCalled();
  });

  it("waits while an invoice, a dialog or typing is open", async () => {
    const view = render(ui());
    await send("hello");
    await pass(IDLE_MS * 3);
    view.rerender(ui("pos", <div role="dialog" />));
    await pass(60_000);
    expect(reload).not.toHaveBeenCalled();
    view.rerender(ui("pos"));
    await act(async () => { window.dispatchEvent(new Event("pointerdown")); });
    await pass(60_000);
    expect(reload).not.toHaveBeenCalled();
    await pass(IDLE_MS);
    expect(reload).toHaveBeenCalledOnce();
  });

  it("does not loop when the new version did not open after a reload", async () => {
    const first = render(ui("home"));
    await send("hello");
    await pass(IDLE_MS + 15_000);
    first.unmount();
    render(ui("home"));
    await send("hello");
    await pass(IDLE_MS + 60_000);
    expect(reload).toHaveBeenCalledOnce();
  });

  it("branch PC: objects when the employee returns, shows the notice while stopping, reloads after it", async () => {
    published = "";
    render(ui("pos"));
    await send("hello");
    await send("update", "hold");
    expect(answers).toEqual([false]);
    await pass(IDLE_MS);
    await send("update", "hold");
    expect(answers).toEqual([false, true]);
    await act(async () => { window.dispatchEvent(new Event("keydown")); await vi.advanceTimersByTimeAsync(10); });
    expect(answers).toEqual([false, true, false]);
    await send("update", "stopping");
    expect(screen.getByRole("alert").textContent).toContain("يجري تحديث البرنامج");
    published = page("app-new.js");
    await send("hello");
    expect(reload).toHaveBeenCalledOnce();
  });

  it("reconnects after a silent line or an error answer", async () => {
    render(ui("home"));
    await send("hello");
    await pass(81_000);
    expect(FakeSource.opened).toBe(2);
    FakeSource.last.close();
    FakeSource.last.onerror?.();
    await pass(3100);
    expect(FakeSource.opened).toBe(3);
  });
});
