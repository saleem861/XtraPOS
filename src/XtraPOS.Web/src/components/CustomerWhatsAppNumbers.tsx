import { useEffect, useState } from "react";
import { deviceHeaders } from "../api/client";
import { formatDateTime } from "../dateFormat";
import type { DeviceSession } from "../types/setup";

interface WhatsAppNumber {
  numberId: number;
  phoneE164: string;
  local: string;
  source: string;
  addedAtUtc?: string | null;
  addedBy?: string | null;
}

/**
 * «أرقام واتساب المربوطة» في استعراض وتعديل الزبون (المالك 25 ديسمبر 2026): كل الأرقام التي يدخل بها الزبون البيع برسالة واتساب.
 * بلا حد أقصى. الرقم يُضاف تلقائياً برسالة من الزبون، أو يدوياً هنا، ويُحذف من هنا.
 */
export function CustomerWhatsAppNumbers({ session, customerId, canEdit }: { session: DeviceSession; customerId: string; canEdit: boolean }) {
  const [numbers, setNumbers] = useState<WhatsAppNumber[] | null>(null);
  const [phone, setPhone] = useState("");
  const [notice, setNotice] = useState("");
  const [busy, setBusy] = useState(false);
  const base = `/api/customers/${customerId}/whatsapp-numbers`;

  useEffect(() => {
    let stop = false;
    void fetch(base, { credentials: "same-origin", headers: deviceHeaders(session) }).then(async (response) => {
      if (stop) return;
      if (!response.ok) { setNotice("تعذر قراءة أرقام واتساب."); return; }
      setNumbers(await response.json() as WhatsAppNumber[]);
    }).catch(() => { if (!stop) setNotice("تعذر قراءة أرقام واتساب."); });
    return () => { stop = true; };
  }, [base, session]);

  async function change(request: Promise<Response>, done: string, failed: string) {
    setBusy(true);
    setNotice("");
    try {
      const response = await request;
      const body = await response.json().catch(() => null) as WhatsAppNumber[] | { message?: string } | null;
      if (!response.ok || !Array.isArray(body)) {
        setNotice((body && !Array.isArray(body) && body.message) || failed);
        return false;
      }
      setNumbers(body);
      setNotice(done);
      return true;
    } catch {
      setNotice(failed);
      return false;
    } finally {
      setBusy(false);
    }
  }

  async function add() {
    if (!phone.trim()) { setNotice("اكتب الرقم أولاً."); return; }
    const added = await change(
      fetch(base, { method: "POST", credentials: "same-origin", headers: { ...deviceHeaders(session), "Content-Type": "application/json" }, body: JSON.stringify({ phone: phone.trim() }) }),
      "تمت إضافة الرقم.",
      "تعذرت إضافة الرقم.");
    if (added) setPhone("");
  }

  function remove(row: WhatsAppNumber) {
    if (!window.confirm(`حذف الرقم ${row.local} من هذا الزبون؟`)) return;
    void change(
      fetch(`${base}/${row.numberId}`, { method: "DELETE", credentials: "same-origin", headers: deviceHeaders(session) }),
      "تم حذف الرقم.",
      "تعذر حذف الرقم.");
  }

  const rows = numbers ?? [];
  return (
    <section className={`membership-compact whatsapp-numbers${rows.length > 0 ? " is-linked" : ""}`} aria-label="أرقام واتساب المربوطة">
      <strong>أرقام واتساب المربوطة</strong>
      <span>{numbers === null ? "…" : rows.length === 0 ? "لا أرقام" : rows.length === 1 ? "رقم واحد" : `${rows.length} أرقام`}</span>
      {rows.length > 0 ? (
        <ul className="membership-accounts" aria-label="الأرقام المربوطة">
          {rows.map((row) => (
            <li key={row.numberId}>
              <em className="membership-provider is-wallet">{row.source === "Manual" ? "أضيف يدوياً" : "برسالة واتساب"}</em>
              <span className="membership-account-name" dir="ltr">{row.local}</span>
              <small><bdi dir="ltr">{row.phoneE164}</bdi> · أضيف {row.addedAtUtc ? formatDateTime(row.addedAtUtc) : "—"}{row.addedBy ? ` · ${row.addedBy}` : ""}</small>
              {canEdit ? <button type="button" disabled={busy} onClick={() => remove(row)}>حذف</button> : null}
            </li>
          ))}
        </ul>
      ) : null}
      {canEdit ? (
        <div className="membership-register-row">
          <label><span>إضافة رقم يدوياً</span><input aria-label="رقم واتساب جديد" dir="ltr" inputMode="tel" placeholder="05xxxxxxxx" value={phone} onChange={(event) => setPhone(event.target.value)} onKeyDown={(event) => { if (event.key === "Enter") { event.preventDefault(); void add(); } }} /></label>
          <button type="button" disabled={busy} onClick={() => void add()}>إضافة الرقم</button>
        </div>
      ) : null}
      {notice ? <p role="status">{notice}</p> : null}
    </section>
  );
}
