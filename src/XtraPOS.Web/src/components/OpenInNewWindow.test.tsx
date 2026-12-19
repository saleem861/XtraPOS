import { act, cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { ItemsMenuScreen } from "./ItemsMenuScreen";
import { NewWindowMenu, screenUrl, takeRequestedScreen } from "./OpenInNewWindow";

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  window.history.replaceState(null, "", "/");
});

describe("فتح بنافذة جديدة", () => {
  it("builds the window address from the screen id", () => {
    expect(screenUrl("audit.sales", { origin: "https://app.vellpos.com", pathname: "/" })).toBe("https://app.vellpos.com/?screen=audit.sales");
  });

  it("reads the requested screen once and removes it from the address", () => {
    window.history.replaceState(null, "", "/?screen=home.pos&x=1");
    expect(takeRequestedScreen()).toBe("home.pos");
    expect(window.location.search).toBe("?x=1");
    expect(takeRequestedScreen()).toBeNull();
  });

  it("right click on a screen card offers «فتح بنافذة جديدة» and opens that screen in a new window", () => {
    const open = vi.spyOn(window, "open").mockReturnValue({} as Window);
    render(
      <>
        <ItemsMenuScreen onBack={() => undefined} onBrowse={() => undefined} onAddItem={() => undefined} />
        <NewWindowMenu />
      </>,
    );
    const card = screen.getByText("إضافة صنف").closest("button")!;
    act(() => { fireEvent.contextMenu(card, { clientX: 200, clientY: 100 }); });
    const item = screen.getByRole("menuitem", { name: "فتح بنافذة جديدة" });
    act(() => { fireEvent.click(item); });
    expect(open).toHaveBeenCalledTimes(1);
    expect(String(open.mock.calls[0][0])).toContain("?screen=items.add");
    expect(screen.queryByRole("menu")).toBeNull();
  });

  it("keeps the browser menu everywhere else and shows a notice when popups are blocked", () => {
    vi.spyOn(window, "open").mockReturnValue(null);
    render(
      <>
        <p>نص عادي</p>
        <button type="button" data-screen="home.pos"><strong>نقطة البيع</strong></button>
        <NewWindowMenu />
      </>,
    );
    const plain = fireEvent.contextMenu(screen.getByText("نص عادي"));
    expect(plain).toBe(true);
    expect(screen.queryByRole("menu")).toBeNull();
    act(() => { fireEvent.contextMenu(screen.getByText("نقطة البيع")); });
    act(() => { fireEvent.click(screen.getByRole("menuitem", { name: "فتح بنافذة جديدة" })); });
    expect(screen.getByRole("alert").textContent).toContain("النوافذ المنبثقة");
    act(() => { fireEvent.keyDown(document, { key: "Escape" }); });
    expect(screen.queryByRole("menu")).toBeNull();
  });
});
