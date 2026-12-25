const SOLD_CART_KEY = "xtrapos-pos-sold-cart";

/** السلة التي أُتمّ بيعها: لا تُستعاد من المسودة لو تعذر تفريغها من ذاكرة المتصفح. */
export function rememberSoldCart(cartId: string) {
  try { localStorage.setItem(SOLD_CART_KEY, cartId); } catch { /* ذاكرة المتصفح غير متاحة */ }
}

export function isSoldCart(cartId: string): boolean {
  try { return localStorage.getItem(SOLD_CART_KEY) === cartId; } catch { return false; }
}
