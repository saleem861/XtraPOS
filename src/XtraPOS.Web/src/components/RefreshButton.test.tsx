import { act, cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { PURCHASE_BACKUP_KEY } from "../inventory/draftAutosave";
import { resetConnectionForTests } from "../offline/connection";
import { BEFORE_REFRESH, refreshNavigation, type BeforeRefreshDetail } from "../pwa/refreshPage";
import { RefreshButton } from "./RefreshButton";
import { installWaitingActivity } from "./waitingActivity";

const press = () => fireEvent.click(screen.getByRole("button", { name: "تحديث" }));
let reload: ReturnType<typeof vi.fn<() => void>>;

beforeEach(() => {
  if (!globalThis.CSS?.escape) vi.stubGlobal("CSS", { escape: (value: string) => value });
  localStorage.clear();
  resetConnectionForTests();
  window.history.replaceState(null, "", "/?apk=1");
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

describe("«تحديث» في هيدر الموبايل", () => {
  it("one tap reloads the page and keeps the address", async () => {
    render(<RefreshButton />);
    press();
    await waitFor(() => expect(reload).toHaveBeenCalledOnce());
    expect(window.location.search).toBe("?apk=1");
  });

  it("returns to the open screen, and to its menu after «رجوع»", async () => {
    const card = (id: string) => <button type="button" data-screen={id}>{id}</button>;
    const view = render(<><RefreshButton />{card("home.audit")}</>);
    fireEvent.click(screen.getByText("home.audit"));
    view.rerender(<><RefreshButton />{card("audit.sales")}</>);
    fireEvent.click(screen.getByText("audit.sales"));
    view.rerender(<RefreshButton />);
    press();
    await waitFor(() => expect(reload).toHaveBeenCalledTimes(1));
    expect(new URLSearchParams(window.location.search).get("screen")).toBe("audit.sales");
    view.unmount();

    const again = render(<><RefreshButton />{card("home.audit")}</>);
    fireEvent.click(screen.getByText("home.audit"));
    again.rerender(<><RefreshButton />{card("audit.sales")}</>);
    fireEvent.click(screen.getByText("audit.sales"));
    again.rerender(<RefreshButton />);
    again.rerender(<><RefreshButton />{card("audit.sales")}</>);
    press();
    await waitFor(() => expect(reload).toHaveBeenCalledTimes(2));
    expect(new URLSearchParams(window.location.search).get("screen")).toBe("home.audit");
  });

  it("an unfinished purchase invoice returns to the menu that offers «استعادة»", async () => {
    localStorage.setItem(PURCHASE_BACKUP_KEY, "{}");
    const view = render(<><RefreshButton /><button type="button" data-screen="purchases.browse">x</button></>);
    fireEvent.click(screen.getByText("x"));
    view.rerender(<RefreshButton />);
    press();
    await waitFor(() => expect(reload).toHaveBeenCalledOnce());
    expect(new URLSearchParams(window.location.search).get("screen")).toBe("home.purchases");
  });

  it("asks before losing typed work, but not for a search field", async () => {
    render(<><RefreshButton /><input aria-label="بحث عن صنف" /><input aria-label="المبلغ" /></>);
    fireEvent.input(screen.getByLabelText("المبلغ"), { target: { value: "50" } });
    press();
    expect(screen.getByRole("dialog", { name: "العمل غير محفوظ" })).toBeTruthy();
    expect(reload).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole("button", { name: "إلغاء" }));

    fireEvent.input(screen.getByLabelText("المبلغ"), { target: { value: "" } });
    fireEvent.input(screen.getByLabelText("بحث عن صنف"), { target: { value: "مارلبورو" } });
    press();
    await waitFor(() => expect(reload).toHaveBeenCalledOnce());
  });

  it("lets the stocktake screen ask in its own way", () => {
    const own = (event: Event) => { (event as CustomEvent<BeforeRefreshDetail>).detail.checked = true; event.preventDefault(); };
    window.addEventListener(BEFORE_REFRESH, own);
    render(<RefreshButton />);
    press();
    window.removeEventListener(BEFORE_REFRESH, own);
    expect(reload).not.toHaveBeenCalled();
    expect(screen.queryByRole("dialog")).toBeNull();
  });

  it("waits for a save in progress before reloading", async () => {
    let finish: (response: Response) => void = () => undefined;
    vi.stubGlobal("fetch", vi.fn(() => new Promise<Response>((resolve) => { finish = resolve; })));
    const uninstall = installWaitingActivity();
    render(<RefreshButton />);
    const save = window.fetch("/api/pos/checkout", { method: "POST" });
    press();
    await act(async () => { await Promise.resolve(); });
    expect(reload).not.toHaveBeenCalled();
    await act(async () => { finish(new Response("{}")); await save; });
    await waitFor(() => expect(reload).toHaveBeenCalledOnce());
    uninstall();
  });

  it("offline without a saved page it explains instead of opening a browser error", async () => {
    resetConnectionForTests(false);
    render(<RefreshButton />);
    press();
    expect(await screen.findByRole("dialog", { name: "لا يوجد اتصال" })).toBeTruthy();
    expect(reload).not.toHaveBeenCalled();
  });
});
