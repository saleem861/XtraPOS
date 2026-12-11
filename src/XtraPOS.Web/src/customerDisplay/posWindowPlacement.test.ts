import { describe, expect, it, vi } from "vitest";
import { isOnOtherScreen, posScreenKey, readPosScreen, rememberPosScreen, returnToPosScreen, type WindowLike } from "./posWindowPlacement";

function memoryStorage(): Storage {
  const data = new Map<string, string>();
  return {
    get length() { return data.size; },
    clear: () => data.clear(),
    getItem: (key) => data.get(key) ?? null,
    key: (index) => [...data.keys()][index] ?? null,
    removeItem: (key) => { data.delete(key); },
    setItem: (key, value) => { data.set(key, String(value)); },
  };
}

const posScreen = { availLeft: 0, availTop: 0, availWidth: 1920, availHeight: 1040, isExtended: true };

function appWindow(screenX: number, extended = true): WindowLike {
  return {
    screen: { ...posScreen, isExtended: extended },
    screenX,
    screenY: 0,
    outerWidth: 1920,
    outerHeight: 1080,
    moveTo: vi.fn(),
    resizeTo: vi.fn(),
  };
}

describe("POS window placement", () => {
  it("remembers the screen the POS window was on when it opened the customer display", () => {
    const storage = memoryStorage();
    rememberPosScreen(posScreen, storage);
    expect(readPosScreen(storage)).toEqual({ left: 0, top: 0, width: 1920, height: 1040 });
  });

  it("moves the main window back when the app opens on the customer screen", () => {
    const storage = memoryStorage();
    rememberPosScreen(posScreen, storage);
    const win = appWindow(1920);
    expect(returnToPosScreen(win, storage)).toBe(true);
    expect(win.moveTo).toHaveBeenCalledWith(0, 0);
    expect(win.resizeTo).toHaveBeenCalledWith(1920, 1040);
  });

  it("leaves the window alone on the POS screen, with one screen, or with nothing remembered", () => {
    const storage = memoryStorage();
    const fresh = appWindow(1920);
    expect(returnToPosScreen(fresh, storage)).toBe(false);
    rememberPosScreen(posScreen, storage);
    const home = appWindow(0);
    expect(returnToPosScreen(home, storage)).toBe(false);
    expect(home.moveTo).not.toHaveBeenCalled();
    expect(isOnOtherScreen(appWindow(1920, false), readPosScreen(storage)!)).toBe(false);
  });

  it("ignores a broken saved value", () => {
    const storage = memoryStorage();
    storage.setItem(posScreenKey, "{bad");
    expect(readPosScreen(storage)).toBeNull();
    expect(returnToPosScreen(appWindow(1920), storage)).toBe(false);
  });
});
