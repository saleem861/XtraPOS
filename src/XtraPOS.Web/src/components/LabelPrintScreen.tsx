import { FileText, History, Minus, Plus, Printer, Search, Settings2, Tag, Trash2, X } from "lucide-react";
import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { createPortal } from "react-dom";
import { createLabelsClient, type LabelItem, type LabelJob, type LabelJobStatus } from "../api/labels";
import { isoDay } from "../api/paymentRegister";
import { createPurchaseClient, type PurchaseInvoiceSummary } from "../api/purchases";
import { formatDate } from "../dateFormat";
import { normalizeDigits } from "../inventory/inventoryRules";
import { agentRequest, labelBoxes, labelProblem, labelsHtml, pagesFor, paperNote, perPage, priceText } from "../labels/layout";
import { openLabelsWindow } from "../labels/printWindow";
import { addItem, ASK_ABOVE, clamp, itemsText, labelsText, lineText, MANUAL, MAX_LABELS, MAX_PER_ITEM, sheetsText, type LabelRow } from "../labels/rows";
import { readLabelSettings, saveLabelSettings, type LabelSettings } from "../labels/settings";
import { readHelperPrinters, setupHelper } from "../labels/helper";
import { readLabelPrinters, type LabelPrinters } from "../labels/printers";
import type { DeviceSession } from "../types/setup";
import { LabelLogScreen } from "./LabelLogScreen";
import { LabelPaperScreen } from "./LabelPaperScreen";
import { LabelFace, LabelSheet, PrinterPin } from "./LabelPreview";
import { ScanWrap } from "./ScanButton";
import { ScreenHeader } from "./ScreenHeader";
import { SuccessToast, type SuccessNotice } from "./SuccessToast";
import { Waiting } from "./Waiting";
import { inBackground } from "./waitingActivity";
import "./employeeCashErrors.css";
import "./purchases.css";
import "./labels.css";

const contents = (rows: LabelRow[]) => rows.map((row) => ({ name: row.itemName, details: row.details, number: row.itemNumber, price: row.price }));

const errorText = (cause: unknown, fallback: string) => (cause instanceof Error && cause.message ? cause.message : fallback);

/**
 * «الأصناف ← طباعة الباركود» (المالك 30 ديسمبر 2026): تمسح الأصناف أو تأتي من فاتورة شراء، ثم زر واحد يطبع كل ملصقاتها.
 * جهاز الفرع يطبع مباشرة على طابعته، والموبايل والجهاز التابع من نافذة طباعة المتصفح. لا يتغير شيء في الأصناف ولا المخزون.
 */
export function LabelPrintScreen({ session, canSetup, canUseInvoices, renderItem, onBack }: {
  session: DeviceSession;
  /** «إعداد الورق والطابعة»: للمدير والمشرف. */
  canSetup: boolean;
  /** «من فاتورة شراء»: لمن يدير الفواتير. */
  canUseInvoices: boolean;
  /** «تسعير»: بطاقة الصنف نفسها. */
  renderItem: (itemId: string, onClose: () => void) => ReactNode;
  onBack: () => void;
}) {
  const client = useMemo(() => createLabelsClient(session), [session]);
  const [settings, setSettings] = useState<LabelSettings>(readLabelSettings);
  const [printers, setPrinters] = useState<LabelPrinters | null>(null);
  const [rows, setRows] = useState<LabelRow[]>([]);
  const [text, setText] = useState("");
  const [found, setFound] = useState<{ text: string; items: LabelItem[] } | null>(null);
  const [picked, setPicked] = useState("");
  const [start, setStart] = useState(0);
  const [busy, setBusy] = useState("");
  const [error, setError] = useState("");
  const [notice, setNotice] = useState<SuccessNotice | null>(null);
  const [view, setView] = useState<"" | "log" | "paper" | "invoices">("");
  const [pricing, setPricing] = useState("");
  const [asking, setAsking] = useState<LabelRow[] | null>(null);
  const input = useRef<HTMLInputElement>(null);
  const request = useRef(0);
  const sending = useRef(false);

  const loadPrinters = useCallback(async () => {
    if (printers && (printers.via === "helper" || printers.canSetup)) {
      setBusy("جاري قراءة الطابعات… إن سألك المتصفح فاضغط «فتح».");
      const answer = await readHelperPrinters(session);
      setBusy("");
      setError(answer.ok ? "" : answer.message);
    }
    setPrinters(await inBackground(() => readLabelPrinters(session)));
  }, [session, printers]);
  const setup = useCallback(async (stopped: () => boolean) => {
    try {
      if (!await setupHelper(session, stopped)) return "لم يكتمل التفعيل. اضغط الزر من جديد وافتح الملف.";
      setSettings(readLabelSettings());
      setPrinters(await inBackground(() => readLabelPrinters(session)));
      return "";
    } catch (cause) {
      return errorText(cause, "تعذر التفعيل. أعد المحاولة.");
    }
  }, [session]);
  useEffect(() => {
    let live = true;
    void inBackground(() => readLabelPrinters(session)).then((list) => { if (live) { setSettings(readLabelSettings()); setPrinters(list); } });
    return () => { live = false; };
  }, [session]);

  const paper = settings.papers.find((entry) => entry.id === settings.paperId) ?? settings.papers[0];
  const printer = settings.printers[paper.id] ?? "";
  const direct = printers !== null && printers.via !== "window";
  const total = rows.reduce((sum, row) => sum + row.count, 0);
  const pages = Math.ceil((total + (paper.kind === "sheet" ? start : 0)) / perPage(paper));
  const registered = session.businessDisplayName || session.businessName || "";
  const company = settings.company ?? registered;
  const batch = useMemo(() => contents(rows), [rows]);
  const sample = rows.find((row) => row.itemId === picked) ?? rows[0];

  function change(patch: Partial<LabelSettings>) {
    const next = { ...settings, ...patch };
    setSettings(next);
    saveLabelSettings(next);
  }

  function pinPrinter(paperId: string, name: string) {
    setError("");
    change({ printers: { ...settings.printers, [paperId]: name } });
    setNotice({ id: Date.now(), title: "ثُبّتت طابعة الباركود", detail: name });
  }

  function put(item: LabelItem) {
    setRows((current) => addItem(current, item));
    setPicked(item.itemId);
    setText("");
    setFound(null);
    setError("");
    input.current?.focus();
  }

  const searchFor = useCallback(async (wanted: string, enter: boolean) => {
    const id = ++request.current;
    try {
      const { items } = await (enter ? client.search(wanted) : inBackground(() => client.search(wanted)));
      if (request.current !== id) return;
      const number = normalizeDigits(wanted).trim();
      const exact = items.find((item) => item.itemNumber === wanted.trim() || item.itemNumber === number);
      if (enter && (exact || items.length === 1)) put(exact ?? items[0]);
      else setFound({ text: wanted, items });
    } catch (cause) {
      if (request.current === id) setError(errorText(cause, "تعذر البحث عن الصنف."));
    }
  }, [client]);

  // نتائج أثناء الكتابة. قارئ الباركود يرسل Enter قبلها فيضاف الصنف مباشرة.
  useEffect(() => {
    const wanted = text.trim();
    if (wanted.length < 2) return;
    const timer = window.setTimeout(() => { void searchFor(wanted, false); }, 350);
    return () => window.clearTimeout(timer);
  }, [text, searchFor]);

  function type(value: string) {
    request.current += 1;
    setText(value);
    setError("");
    if (value.trim().length < 2) setFound(null);
  }

  const setCount = (itemId: string, count: number) =>
    setRows((current) => current.map((row) => row.itemId === itemId ? { ...row, count: clamp(count), source: MANUAL } : row));

  function remove(itemId: string) {
    setRows((current) => current.filter((row) => row.itemId !== itemId));
    input.current?.focus();
  }

  /** بعد «تسعير»: السعر والاسم الجديدان، والعدد كما هو. */
  async function closePricing(itemId: string) {
    setPricing("");
    try {
      const { items } = await client.items([itemId]);
      if (items[0]) setRows((current) => current.map((row) => row.itemId === itemId ? { ...row, ...items[0] } : row));
    } catch (cause) {
      setError(errorText(cause, "تعذر تحديث سعر الصنف."));
    }
  }

  /** يملأ القائمة بأصناف وعدد لكل منها. الصنف الموجود يأخذ العدد الجديد. */
  async function fill(counts: Map<string, number>, source: string, replace: boolean) {
    setBusy("جاري تحميل الأصناف…");
    setError("");
    try {
      const { items } = await client.items([...counts.keys()]);
      const next = items.map((item) => ({ ...item, count: clamp(counts.get(item.itemId) ?? 1), source }));
      const ids = new Set(next.map((row) => row.itemId));
      setRows((current) => [...next, ...(replace ? [] : current.filter((row) => !ids.has(row.itemId)))]);
      setPicked(next[0]?.itemId ?? "");
      if (items.length < counts.size) setError(`${itemsText(counts.size - items.length)} من القائمة لم يعد موجوداً، ولم يُضف.`);
    } catch (cause) {
      setError(errorText(cause, "تعذر تحميل الأصناف."));
    } finally {
      setBusy("");
    }
  }

  async function fromInvoice(invoice: PurchaseInvoiceSummary) {
    setView("");
    setBusy("جاري تحميل الفاتورة…");
    try {
      const { lines } = await createPurchaseClient(session).get(invoice.invoiceId);
      const counts = new Map<string, number>();
      for (const line of lines) if (line.quantity > 0) counts.set(line.itemId, (counts.get(line.itemId) ?? 0) + line.quantity);
      if (counts.size === 0) { setBusy(""); setError("لا توجد أصناف واردة في هذه الفاتورة."); return; }
      await fill(counts, `من فاتورة ${invoice.invoiceNumber}`, false);
    } catch (cause) {
      setBusy("");
      setError(errorText(cause, "تعذر تحميل الفاتورة."));
    }
  }

  function reprint(job: LabelJob) {
    setView("");
    setStart(0);
    void fill(new Map(job.lines.map((line) => [line.itemId, line.count])), "من سجل الطباعة", true);
  }

  function print(list: LabelRow[], agreed = false) {
    if (sending.current || list.length === 0) return;
    setError("");
    const count = list.reduce((sum, row) => sum + row.count, 0);
    if (count > MAX_LABELS) { setError(`أقصى عدد في المرة الواحدة ${MAX_LABELS} ملصق. اطبعها على دفعات.`); return; }
    const boxes = labelBoxes(paper, settings.show, contents(list), company);
    for (const row of list) {
      const problem = labelProblem(row.itemNumber, boxes);
      if (problem) { setPicked(row.itemId); setError(`${row.itemNumber} ${row.itemName}: ${problem}`); return; }
    }
    if (!printers) { setError("جاري قراءة الطابعات. انتظر لحظة ثم اطبع."); return; }
    // نافذة Chrome تقلب الرول العريض وتمشي ملصقات فارغة، فلا تُفتح له.
    if (printers.canSetup && paper.kind === "roll") { setError("فعّل طباعة الباركود على هذا الكمبيوتر أولاً. الخطوات فوق زر الطباعة."); return; }
    if (direct && !printer) { setError("اختر طابعة الباركود واضغط «تثبيت الطابعة» أولاً."); return; }
    const unpriced = settings.show.price ? list.find((row) => row.price === null) : undefined;
    if (unpriced) { setPicked(unpriced.itemId); setError(`${unpriced.itemNumber} ${unpriced.itemName}: بلا سعر. اضغط «تسعير»، أو أخفِ السعر من الملصق.`); return; }
    if (count > ASK_ABOVE && !agreed) { setAsking(list); return; }
    void send(list, count);
  }

  async function send(list: LabelRow[], count: number) {
    // ضغطتان متتاليتان لا ترسلان الملصقات مرتين.
    sending.current = true;
    setAsking(null);
    setBusy(printers?.via === "helper" ? "جاري الإرسال إلى الطابعة… إن سألك المتصفح فضع إشارة «السماح دائماً» واضغط «فتح»." : "جاري الإرسال إلى الطابعة…");
    const jobId = crypto.randomUUID();
    const job = {
      paper,
      show: settings.show,
      company,
      labels: contents(list),
      pages: pagesFor(list.map((row) => row.count), paper, start),
    };
    let status: LabelJobStatus = "Sent";
    let problem: string | null = null;
    let usedPrinter: string | null = printer || null;
    try {
      const answer = await client.print(agentRequest(jobId, printer, job), printers);
      if (answer.unsupported) {
        usedPrinter = null;
        status = openLabelsWindow(labelsHtml(job)) ? "Window" : "Failed";
        if (status === "Failed") problem = "تعذر فتح نافذة الطباعة على هذا الجهاز.";
      } else if (!answer.ok) {
        status = "Failed";
        problem = answer.message || "تعذر الإرسال إلى الطابعة.";
      }
      if (problem) setError(`لم تُرسل: ${problem}`);
      else {
        setStart(0);
        setNotice({ id: Date.now(), title: status === "Window" ? "فُتحت نافذة الطباعة" : "أُرسلت إلى الطابعة", detail: labelsText(count) });
      }
      // الحفظ في السجل لا يُبقي رسالة الانتظار على الشاشة.
      void (async () => {
        const final = await answer.later;
        if (final && !final.ok) {
          status = "Failed";
          problem = final.message || "تعذر الإرسال إلى الطابعة.";
          setNotice(null);
          setError(`لم تُطبع: ${problem}`);
        }
        await inBackground(() => client.saveJob({
          jobId, status, statusNote: problem, paperName: `${paper.name} · ${paperNote(paper)}`, printerName: usedPrinter,
          lines: list.map((row) => ({ itemId: row.itemId, itemNumber: row.itemNumber, itemName: row.itemName, details: row.details || null, count: row.count })),
        }));
      })().catch(() => { if (!problem) setError("أُرسلت الملصقات، لكن لم تُحفظ في سجل الطباعة."); });
    } finally {
      setBusy("");
      window.setTimeout(() => { sending.current = false; }, 800);
    }
  }

  if (pricing) return <>{renderItem(pricing, () => void closePricing(pricing))}</>;
  if (view === "log") return <LabelLogScreen client={client} onReprint={reprint} onBack={() => setView("")} />;
  if (view === "paper") {
    return (
      <LabelPaperScreen
        company={company}
        client={client}
        settings={settings}
        printers={printers}
        onRefreshPrinters={loadPrinters}
        onSetup={setup}
        onPin={pinPrinter}
        onSave={(next) => { setSettings(next); setStart(0); return saveLabelSettings(next); }}
        onBack={() => setView("")}
      />
    );
  }

  return (
    <section className="new-customer sales-review cash-errors labels" dir="rtl" aria-label="طباعة الباركود">
      <ScreenHeader title="طباعة الباركود" onBack={onBack} />
      <div className="cash-errors-body labels-body">
        <div className="labels-main">
          <form className="labels-search labels-panel" onSubmit={(event) => { event.preventDefault(); if (text.trim()) void searchFor(text, true); else input.current?.focus(); }}>
            <label htmlFor="labels-text">امسح الصنف، أو اكتب رقمه أو اسمه</label>
            <div className="labels-search-row">
              <ScanWrap onScan={type} then="submit">
                <input id="labels-text" ref={input} autoFocus type="search" enterKeyHint="search" autoComplete="off" placeholder="رقم الصنف أو اسمه" value={text} onChange={(event) => type(event.target.value)} />
              </ScanWrap>
              <button type="submit" className="labels-button is-dark"><Search aria-hidden="true" />إضافة</button>
              {canUseInvoices ? <button type="button" className="labels-button" onClick={() => setView("invoices")}><FileText aria-hidden="true" />من فاتورة شراء</button> : null}
            </div>
            {found && text.trim() ? (
              found.items.length === 0 ? <p className="labels-none">لا يوجد صنف بهذا الرقم أو الاسم.</p> : (
                <ul className="labels-found" aria-label="نتائج البحث">
                  {found.items.map((item) => (
                    <li key={item.itemId}>
                      <button type="button" onClick={() => put(item)}>
                        <b dir="ltr">{item.itemNumber}</b>
                        <span>{item.itemName}{item.details ? <small>{item.details}</small> : null}</span>
                        <strong dir="ltr">{priceText(item.price) || "—"}</strong>
                      </button>
                    </li>
                  ))}
                </ul>
              )
            ) : null}
          </form>

          {error ? <p className="form-error labels-error" role="alert">{error}</p> : null}

          <div className="labels-list labels-panel">
            <header>
              <strong>{rows.length ? `${itemsText(rows.length)} · ${labelsText(total)}` : "قائمة الملصقات"}</strong>
              <button type="button" onClick={() => setView("log")}><History aria-hidden="true" />سجل الطباعة</button>
              <button type="button" disabled={rows.length === 0} onClick={() => { setRows([]); setStart(0); setError(""); input.current?.focus(); }}><X aria-hidden="true" />مسح القائمة</button>
            </header>
            {rows.length === 0 ? <p className="labels-empty">امسح أول صنف ليظهر هنا.</p> : (
              <ul aria-label="الأصناف">
                {rows.map((row) => (
                  <li key={row.itemId} className={row.itemId === sample?.itemId ? "is-picked" : undefined}>
                    <button type="button" className="labels-item" onClick={() => setPicked(row.itemId)}>
                      <b>{row.itemName}</b>
                      <span><bdi>{row.itemNumber}</bdi>{row.details ? ` · ${row.details}` : ""}</span>
                      <small>{row.source}</small>
                    </button>
                    <strong className="labels-price" dir="ltr">{priceText(row.price) || "بلا سعر"}</strong>
                    <CountField value={row.count} name={row.itemName} onChange={(count) => setCount(row.itemId, count)} />
                    <div className="labels-actions">
                      <button type="button" onClick={() => setPricing(row.itemId)}><Tag aria-hidden="true" />تسعير</button>
                      <button type="button" disabled={!!busy} onClick={() => print([row])}><Printer aria-hidden="true" />طباعة</button>
                      <button type="button" className="is-danger" onClick={() => remove(row.itemId)}><Trash2 aria-hidden="true" />حذف</button>
                    </div>
                  </li>
                ))}
              </ul>
            )}
          </div>
        </div>

        <aside className="labels-side is-main labels-panel" aria-label="الملصق والطباعة">
          <header>
            <strong>نوع الورق</strong>
            {canSetup ? <button type="button" onClick={() => setView("paper")}><Settings2 aria-hidden="true" />إعداد الورق والطابعة</button> : null}
          </header>
          <div className="labels-papers" role="group" aria-label="نوع الورق">
            {settings.papers.map((entry) => (
              <button key={entry.id} type="button" aria-pressed={entry.id === paper.id} onClick={() => { change({ paperId: entry.id }); setStart(0); }}>
                <b>{entry.name}</b><small>{paperNote(entry)}</small>
              </button>
            ))}
          </div>
          <div className="labels-preview">
            <LabelFace paper={paper} show={settings.show} company={company} batch={batch} item={sample} />
            <div className="labels-sheet-box">
              <LabelSheet paper={paper} filled={total} start={start} onStart={paper.kind === "sheet" ? setStart : undefined} />
              <span>{total === 0 ? "لا ملصقات بعد" : paper.kind === "sheet" ? sheetsText(pages) : lineText(pages)}</span>
            </div>
          </div>
          {paper.kind === "sheet" ? <p className="labels-hint">ورقة مستعملة؟ اضغط أول ملصق فارغ فيها، وتبدأ الطباعة منه.</p> : null}
          <div className="labels-show" role="group" aria-label="ما يظهر على الملصق">
            {([["company", "اسم الشركة"], ["name", "اسم الصنف"], ["details", "الحجم واللون"], ["price", "السعر"]] as const).map(([key, label]) => (
              <label key={key}><input type="checkbox" checked={settings.show[key]} onChange={(event) => change({ show: { ...settings.show, [key]: event.target.checked } })} />{label}</label>
            ))}
          </div>
          {settings.show.company ? (
            <label className="labels-company">الاسم المطبوع فوق
              <input
                value={company}
                maxLength={60}
                onChange={(event) => change({ company: event.target.value })}
                onBlur={() => { if (!company.trim() || company.trim() === registered) change({ company: undefined }); }}
              />
            </label>
          ) : null}
          <PrinterPin key={paper.id} printers={printers} value={printer} onPin={(name) => pinPrinter(paper.id, name)} onRefresh={loadPrinters} onSetup={setup} />
          <button type="button" className="labels-print" disabled={total === 0 || !!busy} onClick={() => print(rows)}>
            <Printer aria-hidden="true" />{total ? `طباعة ${labelsText(total)}` : "طباعة"}
          </button>
        </aside>
      </div>
      {busy ? <Waiting variant="overlay" label={busy} /> : null}
      <SuccessToast notice={notice} onClose={() => setNotice(null)} />
      {view === "invoices" ? <InvoicePicker session={session} onPick={(invoice) => void fromInvoice(invoice)} onClose={() => setView("")} /> : null}
      {asking ? createPortal(
        <div className="purchase-dialog-backdrop" role="presentation">
          <div className="purchase-dialog" role="dialog" aria-modal="true" aria-label="تأكيد الطباعة" dir="rtl">
            <h3>طباعة {labelsText(asking.reduce((sum, row) => sum + row.count, 0))}؟</h3>
            <p>العدد كبير. تأكد من العدد ومن وجود ورق كافٍ في الطابعة.</p>
            <div className="purchase-dialog-actions">
              <button type="button" className="primary-button" onClick={() => print(asking, true)}>نعم، اطبع</button>
              <button type="button" onClick={() => setAsking(null)}>رجوع</button>
            </div>
          </div>
        </div>,
        document.body,
      ) : null}
    </section>
  );
}

function CountField({ value, name, onChange }: { value: number; name: string; onChange: (count: number) => void }) {
  const [typed, setTyped] = useState<string | null>(null);
  return (
    <div className="labels-count" role="group" aria-label={`عدد ملصقات ${name}`}>
      <button type="button" aria-label="زيادة" disabled={value >= MAX_PER_ITEM} onClick={() => onChange(value + 1)}><Plus aria-hidden="true" /></button>
      <input
        type="text"
        inputMode="numeric"
        aria-label="عدد الملصقات"
        value={typed ?? String(value)}
        onFocus={(event) => event.currentTarget.select()}
        onChange={(event) => {
          const digits = normalizeDigits(event.target.value).replace(/\D/g, "").slice(0, 3);
          setTyped(digits);
          if (Number(digits) > 0) onChange(Number(digits));
        }}
        onBlur={() => setTyped(null)}
      />
      <button type="button" aria-label="إنقاص" disabled={value <= 1} onClick={() => onChange(value - 1)}><Minus aria-hidden="true" /></button>
    </div>
  );
}

function InvoicePicker({ session, onPick, onClose }: { session: DeviceSession; onPick: (invoice: PurchaseInvoiceSummary) => void; onClose: () => void }) {
  const [search, setSearch] = useState("");
  const [list, setList] = useState<PurchaseInvoiceSummary[] | null>(null);
  const [error, setError] = useState("");
  const load = useCallback(async (text: string) => {
    setError("");
    setList(null);
    const from = new Date();
    from.setMonth(from.getMonth() - 3);
    try {
      // بلا بحث: آخر ثلاثة أشهر. مع بحث: كل الفترات.
      const { invoices } = await createPurchaseClient(session).list({ from: text.trim() ? "" : isoDay(from), to: "", supplier: "", status: "", search: text });
      setList(invoices);
    } catch (cause) {
      setError(errorText(cause, "تعذر تحميل الفواتير."));
    }
  }, [session]);
  // eslint-disable-next-line react-hooks/set-state-in-effect
  useEffect(() => { void load(""); }, [load]);

  return createPortal(
    <div className="purchase-dialog-backdrop" role="presentation" onClick={(event) => { if (event.target === event.currentTarget) onClose(); }}>
      <div className="purchase-dialog labels-invoices" role="dialog" aria-modal="true" aria-label="من فاتورة شراء" dir="rtl">
        <header><h3>من فاتورة شراء</h3><button type="button" aria-label="إغلاق النافذة" onClick={onClose}><X aria-hidden="true" /></button></header>
        <form onSubmit={(event) => { event.preventDefault(); void load(search); }}>
          <input type="search" enterKeyHint="search" autoComplete="off" aria-label="بحث في الفواتير" placeholder="رقم الفاتورة أو التاجر" value={search} onChange={(event) => setSearch(event.target.value)} />
          <button type="submit" className="labels-button is-dark"><Search aria-hidden="true" />بحث</button>
        </form>
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        {!list && !error ? <Waiting label="جاري تحميل الفواتير…" /> : null}
        {list?.length === 0 ? <p className="labels-empty">لا توجد فواتير.</p> : null}
        {list?.length ? (
          <ul>
            {list.slice(0, 100).map((invoice) => (
              <li key={invoice.invoiceId}>
                <button type="button" onClick={() => onPick(invoice)}>
                  <b>فاتورة {invoice.invoiceNumber}{invoice.status === "Draft" ? " (غير مثبّتة)" : ""}</b>
                  <span>{invoice.supplierName || "بلا تاجر"}</span>
                  <small>{formatDate(invoice.invoiceDate)} · {itemsText(invoice.lineCount)}</small>
                </button>
              </li>
            ))}
          </ul>
        ) : null}
      </div>
    </div>,
    document.body,
  );
}
