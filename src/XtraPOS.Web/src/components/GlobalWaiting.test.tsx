import { act, cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { GlobalWaiting } from "./GlobalWaiting";
import { Waiting } from "./Waiting";
import { inBackground, screenReady } from "./waitingActivity";

// شكوى المالك 28 ديسمبر 2026: «يرجى الانتظار» تتكرر وتبقى بعد أن تصبح الشاشة جاهزة.
type Finish = () => Promise<void>;
let finishes: Finish[] = [];

function start(url: string, init?: RequestInit): Finish {
  void window.fetch(url, init);
  return finishes[finishes.length - 1];
}
const wait = (ms: number) => act(async () => { await vi.advanceTimersByTimeAsync(ms); });
const pill = () => screen.queryByText("يرجى الانتظار…");
const tap = () => fireEvent.pointerDown(screen.getByRole("button", { name: "فتح" }));

function Page({ loading = false }: { loading?: boolean }) {
  return (
    <>
      <GlobalWaiting />
      <button type="button">فتح</button>
      <input aria-label="بحث" />
      <div className="sales-keyboard"><button type="button">س</button><button type="button">Enter</button></div>
      {loading ? <Waiting label="جاري التحميل…" /> : null}
    </>
  );
}

beforeEach(() => {
  vi.useFakeTimers();
  finishes = [];
  vi.stubGlobal("fetch", vi.fn(() => new Promise<Response>((resolve) => {
    finishes.push(() => act(async () => { resolve(new Response("{}")); await vi.advanceTimersByTimeAsync(0); }));
  })));
});
afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.useRealTimers();
});

describe("one wait per tap, gone once the screen is ready", () => {
  it("shows for a slow request the user started, and hides when it ends", async () => {
    render(<Page />);
    tap();
    const finish = start("/api/reports");
    await wait(400);
    expect(pill()).toBeNull();
    await wait(200);
    expect(pill()).toBeTruthy();
    await finish();
    await wait(250);
    expect(pill()).toBeNull();
  });

  it("stays away when the screen's own indicator ended while side requests are still running", async () => {
    const view = render(<Page />);
    tap();
    view.rerender(<Page loading />);
    start("/api/side-panel");
    await wait(600);
    view.rerender(<Page />);
    start("/api/later-panel");
    await wait(3000);
    expect(pill()).toBeNull();
  });

  it("a newer tap keeps its own wait when an older indicator ends", async () => {
    const view = render(<Page loading />);
    await wait(100);
    tap();
    start("/api/other-screen");
    view.rerender(<Page />);
    await wait(600);
    expect(pill()).toBeTruthy();
  });

  it("does not come back for reads that start after the tap finished", async () => {
    render(<Page />);
    tap();
    const finish = start("/api/first");
    await wait(100);
    await finish();
    await wait(300);
    start("/api/badge");
    await wait(2000);
    expect(pill()).toBeNull();
  });

  it("stays up without blinking between a save and the read that follows it", async () => {
    render(<Page />);
    tap();
    const save = start("/api/save", { method: "POST" });
    await wait(600);
    expect(pill()).toBeTruthy();
    await save();
    await wait(50);
    expect(pill()).toBeTruthy();
    const read = start("/api/list");
    await wait(300);
    expect(pill()).toBeTruthy();
    await read();
    await wait(250);
    expect(pill()).toBeNull();
  });

  it("screenReady hides reads but keeps a save visible", async () => {
    render(<Page />);
    tap();
    start("/api/cards");
    await wait(600);
    expect(pill()).toBeTruthy();
    act(() => screenReady());
    await wait(0);
    expect(pill()).toBeNull();
    tap();
    start("/api/save", { method: "POST" });
    act(() => screenReady());
    await wait(600);
    expect(pill()).toBeTruthy();
  });

  it("ignores polls, typed letters and the on-screen keyboard, but not Enter", async () => {
    render(<Page />);
    tap();
    inBackground(() => start("/api/poll"));
    await wait(2000);
    expect(pill()).toBeNull();

    const field = screen.getByLabelText("بحث");
    fireEvent.pointerDown(field);
    fireEvent.keyDown(field, { key: "س" });
    fireEvent.pointerDown(screen.getByRole("button", { name: "س" }));
    start("/api/suggest");
    await wait(2000);
    expect(pill()).toBeNull();

    fireEvent.keyDown(field, { key: "Enter" });
    start("/api/search");
    await wait(600);
    expect(pill()).toBeTruthy();
  });

  // صورة المالك 29 ديسمبر 2026 («الرواتب والمستحقات» جاهزة والمؤشر باقٍ): ضغطة بلا طلب بعد انتهاء انتظار سابق مباشرة.
  it("a tap right after a wait ended never leaves the pill stuck", async () => {
    render(<Page />);
    tap();
    const finish = start("/api/first");
    await wait(600);
    expect(pill()).toBeTruthy();
    await finish();
    await wait(100);
    tap();
    await wait(400);
    expect(pill()).toBeNull();
  });

  it("a read that starts long after a tap that asked for nothing is not the user's wait", async () => {
    render(<Page />);
    tap();
    await wait(800);
    start("/api/attendance/mine");
    await wait(2000);
    expect(pill()).toBeNull();
  });
});
