import { useCallback, useEffect, useMemo, useState } from "react";
import { deviceHeaders } from "../api/client";
import { distinctBy } from "../distinct";
import type { DeviceSession } from "../types/setup";
import { FloatingFilters } from "./FloatingFilters";
import { ScreenHeader } from "./ScreenHeader";
import { DateInput } from "./DateInput";
import { formatDate, formatTime, periodText } from "../dateFormat";
import { inBackground } from "./waitingActivity";

interface OperationLogRow {
  serial: number;
  referenceNumber: string;
  operationId: string;
  operationType: string;
  description: string;
  payload: string;
  destinationName: string;
  status: string;
  resultMessage: string;
  attemptCount: number;
  createdAt: string;
}

interface OperationLogPage {
  headSerial: number | null;
  rows: OperationLogRow[];
  destinations: string[];
}

type View = "all" | "done" | "open" | "stuck";

const statusText: Record<string, string> = {
  Pending: "بانتظار التنفيذ",
  Executing: "قيد التنفيذ",
  Completed: "تم التنفيذ",
  Blocked: "متوقف",
  Cancelled: "ملغى",
};

const typeText: Record<string, string> = {
  CompletedSale: "بيعة",
  CreditSale: "بيعة آجلة",
  DebtCollection: "تحصيل دين",
  CollectionReversal: "إلغاء تحصيل",
  CustomerUpsert: "زبون",
  MembershipEnrollment: "عضوية",
  MembershipUpsert: "عضوية",
  CashDrawerCount: "جرد الدرج",
  CashTransferSend: "تحويل مال",
  CashTransferAccept: "استلام تحويل مال",
  CashTransferReject: "رفض تحويل مال",
  CashDrawerDecision: "قرار جرد",
  DeviceSettings: "إعدادات النقطة",
  EmployeeCashErrorAction: "خطأ صندوق",
  CustomerStarThresholds: "نجوم الزبائن",
  QuickItemSet: "الأصناف السريعة",
  StockMovement: "حركة مخزون",
};

const isDone = (row: OperationLogRow) => row.status === "Completed" || row.status === "Cancelled";

/** متوقف = رأس الطابور الذي يمنع ما بعده، أو أمر حالته «متوقف». */
export function isStuck(row: OperationLogRow, headSerial: number | null): boolean {
  return !isDone(row) && (row.serial === headSerial || row.status === "Blocked");
}

export function filterRows(rows: OperationLogRow[], view: View, headSerial: number | null): OperationLogRow[] {
  switch (view) {
    case "done": return rows.filter(isDone);
    case "open": return rows.filter((row) => !isDone(row));
    case "stuck": return rows.filter((row) => isStuck(row, headSerial));
    default: return rows;
  }
}

const csvCell = (value: string | number) => {
  const text = String(value ?? "");
  return /[",\n\r]/.test(text) ? `"${text.replace(/"/g, '""')}"` : text;
};

export function toCsv(rows: OperationLogRow[]): string {
  const header = ["المرجع", "التاريخ", "الوقت", "النوع", "الوصف", "الوجهة", "الحالة", "المحاولات", "النتيجة", "الأمر"];
  const lines = rows.map((row) => [
    row.referenceNumber || row.serial,
    formatDate(row.createdAt),
    formatTime(row.createdAt),
    typeText[row.operationType] ?? row.operationType,
    row.description,
    row.destinationName,
    statusText[row.status] ?? row.status,
    row.attemptCount,
    row.resultMessage ?? "",
    row.payload ?? "",
  ].map(csvCell).join(","));
  return "﻿" + [header.join(","), ...lines].join("\r\n");
}

export function OperationLogScreen({ session, onBack }: { session: DeviceSession; onBack: () => void }) {
  const [page, setPage] = useState<OperationLogPage>({ headSerial: null, rows: [], destinations: [] });
  const [from, setFrom] = useState("");
  const [to, setTo] = useState("");
  const [destination, setDestination] = useState("");
  const [view, setView] = useState<View>("all");
  const [live, setLive] = useState(false);
  const [error, setError] = useState("");
  const [pendingId, setPendingId] = useState("");
  const [openId, setOpenId] = useState("");
  const [copiedId, setCopiedId] = useState("");
  const [confirmDelete, setConfirmDelete] = useState<OperationLogRow | null>(null);

  const load = useCallback(async () => {
    const query = new URLSearchParams();
    if (from) query.set("from", from);
    if (to) query.set("to", to);
    if (destination) query.set("destination", destination);
    const response = await fetch(`/api/operations/log?${query.toString()}`, { credentials: "include", headers: deviceHeaders(session) });
    if (!response.ok) {
      setError("تعذر قراءة سجل الترحيل.");
      return;
    }

    setError("");
    setPage(await response.json() as OperationLogPage);
  }, [session, from, to, destination]);

  useEffect(() => {
    void load();
  }, [load]);

  useEffect(() => {
    if (!live) {
      return;
    }

    const timer = window.setInterval(() => inBackground(() => void load()), 4000);
    return () => window.clearInterval(timer);
  }, [live, load]);

  const counts = useMemo(() => ({
    all: page.rows.length,
    done: page.rows.filter(isDone).length,
    open: page.rows.filter((row) => !isDone(row)).length,
    stuck: page.rows.filter((row) => isStuck(row, page.headSerial)).length,
  }), [page]);
  const rows = useMemo(() => filterRows(page.rows, view, page.headSerial), [page, view]);

  async function retry(row: OperationLogRow) {
    setPendingId(row.operationId);
    const response = await fetch(`/api/operations/log/${row.operationId}/retry`, { method: "POST", credentials: "include", headers: deviceHeaders(session) });
    setPendingId("");
    if (!response.ok) {
      setError("لا يمكن إعادة محاولة هذا الأمر.");
      return;
    }

    await load();
  }

  async function remove(row: OperationLogRow) {
    setPendingId(row.operationId);
    const response = await fetch(`/api/operations/log/${row.operationId}`, { method: "DELETE", credentials: "include", headers: deviceHeaders(session) });
    setPendingId("");
    setConfirmDelete(null);
    if (!response.ok) {
      setError("تعذر حذف الأمر.");
      return;
    }

    await load();
  }

  async function copy(row: OperationLogRow) {
    try {
      await navigator.clipboard.writeText(row.resultMessage);
      setCopiedId(row.operationId);
      window.setTimeout(() => setCopiedId(""), 1500);
    } catch {
      setError("تعذر النسخ.");
    }
  }

  function exportCsv() {
    const blob = new Blob([toCsv(rows)], { type: "text/csv;charset=utf-8" });
    const url = URL.createObjectURL(blob);
    const link = document.createElement("a");
    const stamp = new Date().toISOString().slice(0, 16).replace(/[-:T]/g, "");
    link.href = url;
    link.download = `operation-log-${stamp}.csv`;
    document.body.appendChild(link);
    link.click();
    link.remove();
    URL.revokeObjectURL(url);
  }

  const chips: { key: View; label: string }[] = [
    { key: "all", label: "الكل" },
    { key: "open", label: "غير منفذ" },
    { key: "stuck", label: "متوقف" },
    { key: "done", label: "منفذ" },
  ];

  return (
    <section className="card operation-log-screen">
      <ScreenHeader title="سجل الترحيل" onBack={onBack} />
      <FloatingFilters
        className="operation-log-tools"
        active={!!from || !!to || !!destination}
        summary={from || to ? periodText(from, to, "") : ""}
        resetKey={`${from}|${to}|${destination}|${view}`}
        lead={<>
          <label>من<DateInput value={from} onChange={(event) => setFrom(event.target.value)} /></label>
          <label>إلى<DateInput value={to} onChange={(event) => setTo(event.target.value)} /></label>
        </>}
        main={
          <label>الوجهة
            <select value={destination} onChange={(event) => setDestination(event.target.value)}>
              <option value="">الكل</option>
              {distinctBy(page.destinations, (name) => name).map((name) => <option key={name} value={name}>{name}</option>)}
            </select>
          </label>
        }
      >
        <div className="operation-log-buttons floating-wide">
          <button className="ghost-button" type="button" onClick={() => void load()}>تحديث</button>
          <button className={live ? "primary-button" : "ghost-button"} type="button" aria-pressed={live} onClick={() => setLive((value) => !value)}>
            {live ? "المباشر يعمل" : "مباشر"}
          </button>
          <button className="ghost-button" type="button" disabled={rows.length === 0} onClick={exportCsv}>تصدير CSV</button>
        </div>
      </FloatingFilters>
      <div className="operation-log-chips" role="tablist" aria-label="تصفية الحالة">
        {chips.map((chip) => (
          <button
            key={chip.key}
            type="button"
            role="tab"
            aria-selected={view === chip.key}
            className={`operation-log-chip is-${chip.key}${view === chip.key ? " is-active" : ""}`}
            onClick={() => setView(chip.key)}
          >
            {chip.label}<span>{counts[chip.key]}</span>
          </button>
        ))}
      </div>
      {error ? <p className="form-error">{error}</p> : null}
      {confirmDelete ? (
        <div className="operation-log-warning" role="alertdialog" aria-label="تأكيد حذف أمر الترحيل">
          <p>حذف أمر «{confirmDelete.description}» يوقفه عن الترحيل نهائياً، فلا يصل إلى المركز. البيانات المحلية تبقى.</p>
          <div className="operation-log-actions">
            <button className="primary-button" type="button" disabled={pendingId === confirmDelete.operationId} onClick={() => void remove(confirmDelete)}>تأكيد الحذف</button>
            <button className="ghost-button" type="button" onClick={() => setConfirmDelete(null)}>رجوع</button>
          </div>
        </div>
      ) : null}
      <div className="operation-log-table-wrap">
        <table className="data-table operation-log-table">
          <colgroup>
            <col className="col-ref" />
            <col className="col-when" />
            <col className="col-what" />
            <col className="col-dest" />
            <col className="col-status" />
            <col className="col-result" />
            <col className="col-actions" />
          </colgroup>
          <thead>
            <tr>
              <th>المرجع</th>
              <th>الوقت</th>
              <th>العملية</th>
              <th>الوجهة</th>
              <th>الحالة</th>
              <th>النتيجة</th>
              <th>إجراءات</th>
            </tr>
          </thead>
          <tbody>
            {rows.length === 0 ? (
              <tr><td colSpan={7} className="operation-log-empty">لا توجد أوامر ترحيل.</td></tr>
            ) : rows.map((row) => {
              const stuck = isStuck(row, page.headSerial);
              const head = row.serial === page.headSerial;
              return (
                <tr key={row.operationId} className={stuck ? "operation-log-stuck" : undefined}>
                  <td className="operation-log-ref">{row.referenceNumber || row.serial}</td>
                  <td className="operation-log-when"><span>{formatDate(row.createdAt)}</span><span>{formatTime(row.createdAt)}</span></td>
                  <td className="operation-log-what">
                    <strong>{typeText[row.operationType] ?? row.operationType}</strong>
                    <span>{row.description}</span>
                    {openId === row.operationId ? <code className="operation-log-command">{row.payload}</code> : null}
                  </td>
                  <td>{row.destinationName}</td>
                  <td>
                    <span className={`operation-log-badge is-${row.status.toLowerCase()}`}>{statusText[row.status] ?? row.status}</span>
                    {head ? <span className="operation-log-head">يوقف ما بعده</span> : null}
                    {row.attemptCount > 0 ? <span className="operation-log-attempts">محاولات: {row.attemptCount}</span> : null}
                  </td>
                  <td className="operation-log-result">
                    <span>{row.resultMessage || "—"}</span>
                    {row.resultMessage ? (
                      <button className="operation-log-link" type="button" onClick={() => void copy(row)}>{copiedId === row.operationId ? "نُسخ" : "نسخ"}</button>
                    ) : null}
                  </td>
                  <td>
                    <div className="operation-log-actions">
                      <button className="ghost-button" type="button" disabled={pendingId === row.operationId || isDone(row)} onClick={() => void retry(row)}>إعادة محاولة</button>
                      <button className="ghost-button" type="button" onClick={() => setOpenId(openId === row.operationId ? "" : row.operationId)}>{openId === row.operationId ? "إخفاء" : "تفاصيل"}</button>
                      <button className="ghost-button is-danger" type="button" disabled={pendingId === row.operationId} onClick={() => setConfirmDelete(row)}>حذف</button>
                    </div>
                  </td>
                </tr>
              );
            })}
          </tbody>
        </table>
      </div>
    </section>
  );
}
