// The customer display opens as a second window of the same app, on the second screen.
// Chrome then remembers that screen for the app, so the next time the app opens its main
// window can land on the customer screen. We remember which screen the POS window was on
// when it opened the display, and move the main window back there when the app starts.

export const posScreenKey = "xtrapos-pos-screen";

export interface ScreenRect {
  left: number;
  top: number;
  width: number;
  height: number;
}

type ScreenLike = { availLeft?: number; availTop?: number; availWidth: number; availHeight: number; isExtended?: boolean };

function rectOf(screen: ScreenLike): ScreenRect | null {
  const rect = { left: Number(screen.availLeft ?? 0), top: Number(screen.availTop ?? 0), width: Number(screen.availWidth), height: Number(screen.availHeight) };
  return [rect.left, rect.top, rect.width, rect.height].every(Number.isFinite) && rect.width > 0 && rect.height > 0 ? rect : null;
}

export function readPosScreen(storage: Storage = window.localStorage): ScreenRect | null {
  try {
    const value = JSON.parse(storage.getItem(posScreenKey) ?? "null") as Partial<ScreenRect> | null;
    if (!value) return null;
    return rectOf({ availLeft: value.left, availTop: value.top, availWidth: Number(value.width), availHeight: Number(value.height) });
  } catch {
    return null;
  }
}

/** Called by the POS window just before it opens the customer display. */
export function rememberPosScreen(screen: ScreenLike = window.screen, storage: Storage = window.localStorage) {
  const rect = rectOf(screen);
  if (!rect) return;
  try {
    storage.setItem(posScreenKey, JSON.stringify(rect));
  } catch {
    // Storage can be full or blocked; the window simply stays where Chrome put it.
  }
}

export interface WindowLike {
  screen: ScreenLike;
  screenX: number;
  screenY: number;
  outerWidth: number;
  outerHeight: number;
  moveTo: (x: number, y: number) => void;
  resizeTo: (width: number, height: number) => void;
}

/** True when the middle of the window is outside the remembered POS screen while two screens are attached. */
export function isOnOtherScreen(win: WindowLike, pos: ScreenRect) {
  if (win.screen.isExtended === false) return false;
  const x = win.screenX + win.outerWidth / 2;
  const y = win.screenY + win.outerHeight / 2;
  return x < pos.left || x >= pos.left + pos.width || y < pos.top || y >= pos.top + pos.height;
}

/** Called once when the main app opens (never by the customer display page). Returns true if it moved the window. */
export function returnToPosScreen(win: WindowLike = window as unknown as WindowLike, storage: Storage = window.localStorage) {
  const pos = readPosScreen(storage);
  if (!pos || !isOnOtherScreen(win, pos)) return false;
  try {
    // Works for the installed app window and popups; an ordinary browser tab ignores it.
    win.moveTo(pos.left, pos.top);
    win.resizeTo(pos.width, pos.height);
    return true;
  } catch {
    return false;
  }
}

/** True when the window already covers the usable area of the screen it is on (a little slack for window borders). */
export function coversScreen(win: WindowLike, slack = 16) {
  const rect = rectOf(win.screen);
  if (!rect) return true;
  return win.screenX <= rect.left + slack
    && win.screenY <= rect.top + slack
    && win.screenX + win.outerWidth >= rect.left + rect.width - slack
    && win.screenY + win.outerHeight >= rect.top + rect.height - slack;
}

/**
 * Customer display only: grows the window to fill the screen it is on, the customer screen.
 * It never fills the cashier's own screen, so a display that opened there stays small until
 * it is dragged to the customer screen. Returns true if it resized the window.
 */
export function fillCustomerScreen(win: WindowLike = window as unknown as WindowLike, storage: Storage = window.localStorage) {
  const pos = readPosScreen(storage);
  if (pos && !isOnOtherScreen(win, pos)) return false;
  if (coversScreen(win)) return false;
  const rect = rectOf(win.screen);
  if (!rect) return false;
  try {
    win.moveTo(rect.left, rect.top);
    win.resizeTo(rect.width, rect.height);
    return true;
  } catch {
    return false;
  }
}
