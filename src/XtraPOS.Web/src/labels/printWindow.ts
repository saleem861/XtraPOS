let last: HTMLIFrameElement | null = null;

/**
 * يفتح نافذة طباعة المتصفح لصفحات الملصقات. الإطار يبقى حتى الطباعة التالية، لأن الهاتف يعيد قراءة الصفحات
 * بعد اختيار الورق. false: تعذر فتحها.
 */
export function openLabelsWindow(html: string): boolean {
  last?.remove();
  const frame = document.createElement("iframe");
  frame.setAttribute("aria-hidden", "true");
  frame.tabIndex = -1;
  frame.style.cssText = "position:fixed;width:0;height:0;border:0;visibility:hidden";
  document.body.appendChild(frame);
  last = frame;
  const target = frame.contentWindow;
  if (!target) return false;
  try {
    target.document.open();
    target.document.write(html);
    target.document.close();
    target.focus();
    target.print();
    return true;
  } catch {
    return false;
  }
}
