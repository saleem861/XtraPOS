import { ArrowDown, ArrowUp } from "lucide-react";
import { useMemo, useState, type ReactNode } from "react";
import type { AttendanceClient } from "../api/attendance";
import { buildAttendancePrintHtml, type PrintReport } from "../attendance/attendancePrint";
import { isPhoneUi } from "../centralHost/mobile";
import { openPrintHtml } from "../inventory/followUpPrint";

export interface AttendanceColumn<T> {
  title: string;
  /** النص المعروض، وهو نفسه في الطباعة وExcel. */
  text: (row: T) => string;
  /** قيمة الترتيب إن اختلفت عن النص. */
  sort?: (row: T) => string | number | null;
  render?: (row: T) => ReactNode;
  /** خلية سطر الإجمالي. */
  total?: string;
}

interface Sort { index: number; descending: boolean }

function sortRows<T>(rows: T[], columns: AttendanceColumn<T>[], sort: Sort | null): T[] {
  const column = sort ? columns[sort.index] : undefined;
  if (!sort || !column) return rows;
  const value = column.sort ?? column.text;
  return [...rows].sort((a, b) => {
    const [first, second] = [value(a), value(b)];
    // الفارغ آخراً في الاتجاهين.
    if (first === null || second === null) return first === second ? 0 : first === null ? 1 : -1;
    const order = typeof first === "number" && typeof second === "number" ? first - second : String(first).localeCompare(String(second), "ar", { numeric: true });
    return sort.descending ? -order : order;
  });
}

/** جدول واحد لكل قوائم الدوام: ترتيب بأي عمود وسطر إجمالي. على الموبايل بطاقات، إلا `dense` القصيرة الأعمدة. */
export function AttendanceTable<T>({ columns, rows, rowKey, empty, dense = false, onRow, actions }: {
  columns: AttendanceColumn<T>[];
  rows: T[];
  rowKey: (row: T) => string;
  empty: string;
  dense?: boolean;
  onRow?: (row: T) => void;
  actions?: (row: T) => ReactNode;
}) {
  const [sort, setSort] = useState<Sort | null>(null);
  const sorted = useMemo(() => sortRows(rows, columns, sort), [rows, columns, sort]);
  const cards = !dense && isPhoneUi();
  const totals = rows.length > 1 && columns.some((column) => column.total !== undefined);
  const choose = (index: number) => setSort((current) => (current?.index === index ? (current.descending ? null : { index, descending: true }) : { index, descending: false }));
  const first = (row: T, column: AttendanceColumn<T>) => {
    const content = column.render?.(row) ?? column.text(row);
    return onRow ? <button type="button" className="cash-errors-link" onClick={(event) => { event.stopPropagation(); onRow(row); }}>{content}</button> : content;
  };

  if (!rows.length) return <p className="cash-errors-empty attendance-empty">{empty}</p>;
  return (
    <>
      {cards && rows.length > 1 ? (
        <label className="attendance-sort">ترتيب حسب
          <select value={sort ? `${sort.index}${sort.descending ? "d" : ""}` : ""} onChange={(event) => setSort(event.target.value ? { index: Number.parseInt(event.target.value, 10), descending: event.target.value.endsWith("d") } : null)}>
            <option value="">الافتراضي</option>
            {columns.flatMap((column, index) => [
              <option key={index} value={String(index)}>{column.title} (تصاعدي)</option>,
              <option key={`${index}d`} value={`${index}d`}>{column.title} (تنازلي)</option>,
            ])}
          </select>
        </label>
      ) : null}
      <div className={`cash-errors-table attendance-table${cards ? " is-cards" : ""}${dense ? " is-dense" : ""}`}>
        <table>
          <thead>
            <tr>
              {columns.map((column, index) => (
                <th key={column.title} aria-sort={sort?.index === index ? (sort.descending ? "descending" : "ascending") : undefined}>
                  <button type="button" onClick={() => choose(index)}>
                    {column.title}{sort?.index === index ? sort.descending ? <ArrowDown aria-hidden="true" /> : <ArrowUp aria-hidden="true" /> : null}
                  </button>
                </th>
              ))}
              {actions ? <th>الإجراء</th> : null}
            </tr>
          </thead>
          <tbody>
            {sorted.map((row) => (
              <tr key={rowKey(row)} className={onRow ? "is-link" : undefined} onClick={onRow ? () => onRow(row) : undefined}>
                {columns.map((column, index) => <td key={column.title} data-label={column.title}>{index === 0 ? first(row, column) : column.render?.(row) ?? column.text(row)}</td>)}
                {actions ? <td className="attendance-actions" onClick={(event) => event.stopPropagation()}>{actions(row)}</td> : null}
              </tr>
            ))}
          </tbody>
          {totals ? (
            <tfoot><tr>{columns.map((column, index) => <td key={column.title} data-label={column.title}>{column.total ?? (index === 0 ? "الإجمالي" : "")}</td>)}{actions ? <td /> : null}</tr></tfoot>
          ) : null}
        </table>
      </div>
    </>
  );
}

/** نفس أعمدة الجدول وصفوفه للطباعة وExcel. */
export function reportOf<T>(title: string, meta: string[], columns: AttendanceColumn<T>[], rows: T[], facts?: [string, string][]): PrintReport {
  return {
    title,
    meta,
    facts,
    headers: columns.map((column) => column.title),
    rows: rows.map((row) => columns.map((column) => column.text(row))),
    footer: rows.length > 1 && columns.some((column) => column.total !== undefined) ? columns.map((column, index) => column.total ?? (index === 0 ? "الإجمالي" : "")) : undefined,
  };
}

export function printReport(report: PrintReport) {
  openPrintHtml(buildAttendancePrintHtml(report));
}

export async function downloadReport(client: AttendanceClient, report: PrintReport) {
  const blob = await client.exportExcel({
    title: report.title,
    meta: [...report.meta, ...(report.facts ?? []).map(([label, value]) => `${label}: ${value}`)],
    headers: report.headers,
    rows: report.footer ? [...report.rows, report.footer] : report.rows,
  });
  const link = document.createElement("a");
  link.href = URL.createObjectURL(blob);
  link.download = `${report.title.replace(/[\\/:*?"<>|]/g, "-")}.xlsx`;
  link.click();
  URL.revokeObjectURL(link.href);
}
