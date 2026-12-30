import { Search, X } from "lucide-react";
import { KeyboardToggle, useFullKeyboardVisible } from "./keyboardVisibility";
import { ScanWrap } from "./ScanButton";
import { useRef, useState } from "react";
import type { PurchaseItemInfo } from "../api/purchases";
import { isPhoneUi } from "../centralHost/mobile";

/** أقل ما تحتاجه النافذة من الصنف. */
interface SearchItem {
  itemId: string;
  itemNumber: string;
  itemName: string;
}

const ARABIC_ROWS = [
  ["1", "2", "3", "4", "5", "6", "7", "8", "9", "0"],
  ["ض", "ص", "ث", "ق", "ف", "غ", "ع", "ه", "خ", "ح", "ج"],
  ["ش", "س", "ي", "ب", "ل", "ا", "ت", "ن", "م", "ك", "ط"],
  ["ئ", "ء", "ؤ", "ر", "لا", "ى", "ة", "و", "ز", "ظ"],
];

const ENGLISH_ROWS = [
  ["1", "2", "3", "4", "5", "6", "7", "8", "9", "0"],
  ["q", "w", "e", "r", "t", "y", "u", "i", "o", "p"],
  ["a", "s", "d", "f", "g", "h", "j", "k", "l"],
  ["z", "x", "c", "v", "b", "n", "m"],
];

const money = (value: number | null | undefined) =>
  value === null || value === undefined ? "—" : value.toLocaleString("en-US", { minimumFractionDigits: 2, maximumFractionDigits: 4 });

/** سعر البيع إن كان الصنف يحمله (أصناف الفواتير)، وإلا لا شيء. */
function priceOf(item: SearchItem): string | null {
  return "salePrice" in item ? money((item as Partial<PurchaseItemInfo>).salePrice) : null;
}

function costOf(item: SearchItem): string {
  return "currentCost" in item ? money((item as Partial<PurchaseItemInfo>).currentCost) : "—";
}

/**
 * نافذة «بحث عن صنف» بشكل نافذة شاشة البيع: اسم الصنف أو رقمه، النتائج، ولوحة الحروف والأرقام.
 * العمود الثالث التكلفة افتراضياً (الفواتير)، أو ما تمرّره الشاشة (الكمية في التحويل).
 */
export function PurchaseItemSearch<T extends SearchItem = PurchaseItemInfo>({ client, onPick, onClose, extraTitle = "التكلفة", extraValue = costOf }: {
  client: { items: (search: string) => Promise<{ items: T[] }> };
  onPick: (item: T) => void;
  onClose: () => void;
  extraTitle?: string;
  extraValue?: (item: T) => string;
}) {
  const [text, setText] = useState("");
  const [results, setResults] = useState<T[]>([]);
  const [done, setDone] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [selected, setSelected] = useState(-1);
  const [lang, setLang] = useState<"ar" | "en">("ar");
  const inputRef = useRef<HTMLInputElement>(null);
  // الهاتف: لوحة النظام بدل لوحة الشاشة، وكل نتيجة بطاقة فيها الرقم والاسم كاملين والسعر.
  const phone = isPhoneUi();
  const [keyboardOpen] = useFullKeyboardVisible();

  async function run() {
    const query = text.trim();
    if (!query) return;
    setBusy(true);
    setError("");
    try {
      const found = await client.items(query);
      setResults(found.items);
      setSelected(found.items.length > 0 ? 0 : -1);
      setDone(true);
    } catch (cause) {
      setError(cause instanceof Error && cause.message ? cause.message : "تعذر البحث عن الصنف.");
    } finally {
      setBusy(false);
      inputRef.current?.focus();
    }
  }

  function write(key: string) {
    setText((current) => current + key);
    setDone(false);
    inputRef.current?.focus();
  }

  function backspace() {
    setText((current) => current.slice(0, -1));
    setDone(false);
  }

  return (
    <div className="pos-overlay purchase-search-overlay" data-own-enter="">
      <div className="pos-modal pos-search-dialog pos-search-desktop purchase-search-dialog" role="dialog" aria-label="بحث عن صنف">
        <form className="pos-search" onSubmit={(event) => { event.preventDefault(); void run(); }}>
          <header className="pos-search-headbar">
            <h3><Search aria-hidden="true" />بحث عن صنف</h3>
            <button type="button" className="pos-search-close" aria-label="إغلاق" onClick={onClose}><X aria-hidden="true" /></button>
          </header>
          <div className="pos-search-row">
            <ScanWrap onScan={(code) => { setText(code); setDone(false); }} then="enter">
              <input
                ref={inputRef}
                autoFocus
                enterKeyHint="search"
                aria-label="نص البحث"
                value={text}
                placeholder="اسم الصنف أو رقم الصنف..."
                onChange={(event) => { setText(event.target.value); setDone(false); }}
                onKeyDown={(event) => {
                  // Enter: بعد عرض النتائج يُدخل الصنف المحدد، وإلا يبحث. لا يصل Enter لأي شاشة خلف النافذة.
                  if (event.key === "Enter") {
                    event.preventDefault();
                    event.stopPropagation();
                    const item = done ? results[selected] : undefined;
                    if (item) onPick(item);
                    else void run();
                    return;
                  }
                  if (event.key === "Escape") { event.preventDefault(); onClose(); return; }
                  if (event.key === "ArrowDown") { event.preventDefault(); setSelected((index) => Math.min(results.length - 1, index + 1)); }
                  if (event.key === "ArrowUp") { event.preventDefault(); setSelected((index) => Math.max(0, index - 1)); }
                }}
              />
            </ScanWrap>
            <button className="nav-button" type="submit" disabled={busy}>عرض النتائج</button>
          </div>
          {done ? <p className="pos-search-count">{results.length} نتيجة</p> : null}
          {error ? <p className="status-error">{error}</p> : null}
          <div className="pos-search-table" role="table" aria-label="نتائج البحث">
            {phone ? null : <div className="pos-search-columns" role="row">
              <span role="columnheader">رقم الصنف</span>
              <span role="columnheader">اسم الصنف</span>
              <span role="columnheader">{extraTitle}</span>
            </div>}
            <div className="pos-search-body">
              {results.map((item, index) => phone ? (
                <button key={item.itemId} type="button" className={`pos-search-card${index === selected ? " is-selected" : ""}`} onClick={() => onPick(item)}>
                  <span className="pos-search-card-number" dir="ltr">{item.itemNumber}</span>
                  {priceOf(item) !== null ? <span className="pos-search-card-price">السعر <b dir="ltr">{priceOf(item)}</b></span> : null}
                  <span className="pos-search-card-name">{item.itemName}</span>
                  <span className="pos-search-card-extra">{extraTitle}: <b dir="ltr">{extraValue(item)}</b></span>
                </button>
              ) : (
                <button key={item.itemId} type="button" className={index === selected ? "is-selected" : undefined} onClick={() => onPick(item)}>
                  <span role="cell">{item.itemNumber}</span>
                  <span role="cell">{item.itemName}</span>
                  <span role="cell">{extraValue(item)}</span>
                </button>
              ))}
              {done && !error && results.length === 0 ? <p className="pos-search-empty">لا توجد أصناف مطابقة للبحث</p> : null}
            </div>
          </div>
          {phone || !keyboardOpen ? null : <div className="pos-search-keys">
            <div className="pos-search-letters">
              {(lang === "ar" ? ARABIC_ROWS : ENGLISH_ROWS).map((row) => (
                <div key={row.join("")} style={{ gridTemplateColumns: `repeat(${row.length}, minmax(0, 1fr))` }}>
                  {row.map((key) => (
                    <button key={key} type="button" onMouseDown={(event) => event.preventDefault()} onClick={() => write(key)}>{key}</button>
                  ))}
                </div>
              ))}
              <div className="is-actions">
                <button type="button" onMouseDown={(event) => event.preventDefault()} onClick={() => setLang(lang === "ar" ? "en" : "ar")}>{lang === "ar" ? "EN" : "AR"}</button>
                <button type="button" className="is-space" onMouseDown={(event) => event.preventDefault()} onClick={() => write(" ")}>مسافة</button>
                <button type="button" onMouseDown={(event) => event.preventDefault()} onClick={backspace}>BS</button>
                <button type="button" className="is-enter" aria-label="تنفيذ البحث" onMouseDown={(event) => event.preventDefault()} onClick={() => void run()}>إدخال</button>
              </div>
            </div>
            <div className="pos-search-num" dir="ltr">
              <button type="button" className="is-del" onMouseDown={(event) => event.preventDefault()} onClick={() => { setText(""); setDone(false); }}>Del</button>
              <button type="button" onMouseDown={(event) => event.preventDefault()} onClick={backspace}>BS</button>
              {["7", "8", "9", "4", "5", "6", "1", "2", "3", "0"].map((key) => (
                <button key={key} type="button" className={key === "0" ? "is-wide" : undefined} onMouseDown={(event) => event.preventDefault()} onClick={() => write(key)}>{key}</button>
              ))}
              <button type="button" className="is-enter" onMouseDown={(event) => event.preventDefault()} onClick={() => void run()}>Enter</button>
            </div>
          </div>}
          <div className="pos-search-foot">
            <KeyboardToggle />
            <button className="primary-button" type="button" disabled={selected < 0 || !results[selected]} onClick={() => { const item = results[selected]; if (item) onPick(item); }}>إدخال</button>
          </div>
        </form>
      </div>
    </div>
  );
}
