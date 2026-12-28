import { useEffect, useRef, useState } from "react";
import QRCode from "qrcode";
import { deviceHeaders } from "../api/client";
import { traceUi } from "../diagnostics/trace";
import { pendingEnrollmentKey, readNewCustomerDraft } from "../membership/newCustomerDraft";
import { phoneMembershipUrl, publicMembershipOrigin } from "../membership/phoneMembershipUrl";
import { membershipFieldText, savedMembershipIdentity } from "../membership/savedIdentity";
import type { DeviceSession } from "../types/setup";
import { formatDateTime } from "../dateFormat";
import { isCustomerDisplayOpen } from "../customerDisplay/customerDisplay";
import { membershipDisplayChannel } from "./MembershipQr";
import { smartMembership } from "../membership/smartMembership";
import { inBackground } from "./waitingActivity";

/** رمز التسجيل على شاشة الزبون (م3، 8 ديسمبر): Pending يعرضه، وVerified/Closed يخفيه. */
function postToDisplay(status: "Pending" | "Verified" | "Closed", url = "") {
  if (typeof BroadcastChannel !== "function") return;
  const channel = new BroadcastChannel(membershipDisplayChannel);
  channel.postMessage({ type: "qr", url, status });
  channel.close();
}

interface Summary {
  configured?: boolean;
  activeSessions?: number;
  providers?: string[];
  lastVerifiedAtUtc?: string | null;
  display?: string | null;
  accounts?: MembershipAccount[];
}

/** حساب مربوط بالزبون (ملاحظة 3): الزبون يملك حساباً أو أكثر. */
interface MembershipAccount {
  identityId: string;
  provider: string;
  display: string;
  linkedAtUtc?: string | null;
  lastAuthenticatedAtUtc?: string | null;
}

export function CustomerMembershipSection({ session, customerId, identityKey = "", canUnlink, canExcept = false, exceptionLocked = false, canApproveException = false, pendingEnrollment = false, hideCard = false, onBeforeEnroll, onPending, onException }: {
  /** التحقق بالواتساب مضبوط (25 ديسمبر 2026): زر تسجيل البطاقة يختفي، والبطاقات المربوطة سابقاً تبقى ظاهرة. */
  hideCard?: boolean;
  session: DeviceSession;
  customerId: string;
  identityKey?: string;
  canUnlink: boolean;
  canExcept?: boolean;
  exceptionLocked?: boolean;
  canApproveException?: boolean;
  pendingEnrollment?: boolean;
  onBeforeEnroll?: () => void;
  onPending?: (attemptId: string, display: string) => void;
  onException?: (enabled: boolean) => void;
}) {
  const [summary, setSummary] = useState<Summary | null>(null);
  const [open, setOpen] = useState(false);
  const [notice, setNotice] = useState("");
  const [exceptionPending, setExceptionPending] = useState(false);
  const [withoutMembership, setWithoutMembership] = useState(false);
  const [qrImage, setQrImage] = useState("");
  const [qrToken, setQrToken] = useState("");
  const [qrError, setQrError] = useState("");
  // الرمز ظاهر على شاشة الزبون بدل شاشة البائع.
  const [qrOnDisplay, setQrOnDisplay] = useState(false);
  const qrOnDisplayRef = useRef(false);
  qrOnDisplayRef.current = qrOnDisplay;
  const onPendingRef = useRef(onPending);
  onPendingRef.current = onPending;

  async function startQr() {
    onBeforeEnroll?.();
    const draft = customerId ? null : readNewCustomerDraft();
    setQrError("");
    setQrImage("");
    setQrToken("");
    const response = await fetch("/api/membership/enrollment-qr", {
      method: "POST",
      credentials: "same-origin",
      headers: { ...deviceHeaders(session), "Content-Type": "application/json" },
      // زبون جديد لم يُحفظ بعد: الاسم والجوال المكتوبان في الشاشة يظهران على بطاقة المحفظة التي يضيفها الزبون.
      body: JSON.stringify({ customerId: customerId || null, customerName: customerId ? null : draft?.name ?? null, customerPhone: customerId ? null : draft?.whatsAppLocal ?? null }),
    });
    const body = await response.json().catch(() => ({})) as { token?: string; message?: string; enrollUrl?: string };
    if (!response.ok || !body.token) {
      const message = body.message || "تعذر توليد رمز العضوية.";
      setQrError(message);
      traceUi("customer", "enrollment-qr", message);
      return;
    }
    traceUi("customer", "enrollment-qr", "created");
    // قرار المالك 19 ديسمبر 2026: التسجيل ببطاقة العضوية (البصمة) فقط؛ الرمز يفتح صفحة البطاقة مباشرة، لا اختيار حساب Google/Apple.
    const url = (phoneMembershipUrl(body.enrollUrl) || phoneMembershipUrl(`${publicMembershipOrigin}/membership/enroll/${body.token}`)).replace("/membership/enroll/", "/membership/card/");
    if (!url) {
      setQrError("رابط العضوية غير معد على الموقع العام.");
      return;
    }
    const onDisplay = await isCustomerDisplayOpen();
    if (onDisplay) postToDisplay("Pending", url);
    setQrOnDisplay(onDisplay);
    setQrToken(body.token);
    setQrImage(await QRCode.toDataURL(url, { margin: 1, width: 220 }));
  }

  // عند إغلاق الرمز أو انتهاء التسجيل يختفي من شاشة الزبون.
  useEffect(() => {
    if (qrToken || !qrOnDisplay) return;
    postToDisplay("Closed");
    setQrOnDisplay(false);
  }, [qrToken, qrOnDisplay]);
  useEffect(() => () => { if (qrOnDisplayRef.current) postToDisplay("Closed"); }, []);

  useEffect(() => {
    if (!qrToken) return undefined;
    let alive = true;
    const look = () => {
      void inBackground(() => fetch(`/api/membership/enrollment-qr/${encodeURIComponent(qrToken)}`, { credentials: "same-origin", headers: deviceHeaders(session) })).then(async (response) => {
        if (!alive) return;
        const body = await response.json().catch(() => ({})) as { status?: string; display?: string; attemptId?: string };
        traceUi("customer", "enrollment-poll", response.ok ? (body.status ?? "unknown") : String(response.status));
        if (!response.ok || body.status !== "Ready" || !body.attemptId) return;
        const takenResponse = await fetch(`/api/membership/enrollment/attempt/${encodeURIComponent(body.attemptId)}/taken${customerId ? `?customerId=${encodeURIComponent(customerId)}` : ""}`, { credentials: "same-origin", headers: deviceHeaders(session) });
        const takenBody = takenResponse.ok ? await takenResponse.json().catch(() => ({})) as { taken?: boolean } : null;
        if (!alive) return;
        if (!takenBody) {
          alive = false;
          setNotice("تعذر التحقق من مفتاح التعريف.");
          setQrImage("");
          setQrToken("");
          return;
        }
        if (takenBody.taken) {
          alive = false;
          sessionStorage.removeItem(pendingEnrollmentKey);
          onPendingRef.current?.("", "");
          setNotice("مفتاح التعريف مستخدم بالفعل.");
          setQrImage("");
          setQrToken("");
          return;
        }
        alive = false;
        if (qrOnDisplayRef.current) postToDisplay("Verified");
        qrOnDisplayRef.current = false;
        setQrOnDisplay(false);
        sessionStorage.setItem(pendingEnrollmentKey, body.attemptId);
        onPendingRef.current?.(body.attemptId, body.display ?? "");
        setNotice("تم التحقق بنجاح");
        setQrImage("");
        setQrToken("");
      }).catch(() => undefined);
    };
    look();
    const timer = window.setInterval(look, 1000);
    return () => { alive = false; window.clearInterval(timer); };
  }, [qrToken, session]);

  useEffect(() => {
    if (!customerId || !smartMembership.enabled) return;
    let stop = false;
    void fetch(`/api/customers/${customerId}/membership`, { credentials: "same-origin", headers: deviceHeaders(session) }).then(async (response) => {
      if (stop) return;
      if (!response.ok) {
        setNotice("تعذر قراءة حالة العضوية.");
        return;
      }
      setSummary(await response.json() as Summary);
    }).catch(() => { if (!stop) setNotice("تعذر قراءة حالة العضوية."); });
    return () => { stop = true; };
  }, [customerId, identityKey]);

  async function revoke() {
    const response = await fetch(`/api/customers/${customerId}/membership/revoke-all`, { method: "POST", credentials: "same-origin", headers: deviceHeaders(session) });
    setNotice(response.ok ? "تم إلغاء الجلسات النشطة." : "تعذر إلغاء الجلسات.");
    if (response.ok) {
      const next = await fetch(`/api/customers/${customerId}/membership`, { credentials: "same-origin", headers: deviceHeaders(session) });
      if (next.ok) setSummary(await next.json() as Summary);
    }
  }

  async function unlink() {
    if (!window.confirm("إلغاء ربط كل حسابات هذا الزبون؟")) return;
    const response = await fetch(`/api/customers/${customerId}/membership/unlink`, { method: "POST", credentials: "same-origin", headers: deviceHeaders(session) });
    setNotice(response.ok ? "تم إلغاء ربط كل الحسابات." : "تعذر إلغاء الربط.");
    if (response.ok) setSummary({ configured: summary?.configured, activeSessions: 0, providers: [], accounts: [] });
  }

  async function unlinkAccount(account: MembershipAccount) {
    if (!window.confirm(`إلغاء ربط الحساب ${account.display}؟ تبقى حسابات الزبون الأخرى.`)) return;
    const response = await fetch(`/api/customers/${customerId}/membership/accounts/${encodeURIComponent(account.identityId)}/unlink`, { method: "POST", credentials: "same-origin", headers: deviceHeaders(session) });
    setNotice(response.ok ? "تم إلغاء ربط الحساب." : "تعذر إلغاء ربط الحساب.");
    if (!response.ok) return;
    const next = await fetch(`/api/customers/${customerId}/membership`, { credentials: "same-origin", headers: deviceHeaders(session) });
    if (next.ok) setSummary(await next.json() as Summary);
  }

  useEffect(() => {
    if (!customerId) return;
    void fetch(`/api/customers/${customerId}/membership/exception`, { credentials: "same-origin", headers: deviceHeaders(session) }).then(async (response) => {
      if (!response.ok) return;
      const body = await response.json() as { pending?: boolean };
      setExceptionPending(Boolean(body.pending));
    }).catch(() => undefined);
  }, [customerId]);

  const scannedIdentity = savedMembershipIdentity(identityKey);
  // الخانة تعرض كل حسابات الزبون مفصولة بفاصلة، ومعها الحساب الجديد الذي ينتظر الحفظ.
  const shownIdentity = customerId
    ? membershipFieldText((summary?.accounts ?? []).map((account) => account.display), scannedIdentity, summary?.display)
    : scannedIdentity;
  const enrollLabel = customerId || pendingEnrollment ? "تعديل العضوية (بطاقة بالبصمة)" : "تسجيل عضوية (بطاقة بالبصمة)";
  const dialog = qrImage ? (
    <div className="membership-dialog-backdrop" role="presentation">
      <div className="membership-dialog" role="dialog" aria-label="رمز العضوية">
        <h2>امسح رمز بطاقة العضوية</h2>
        {qrOnDisplay
          ? <p>الرمز ظاهر على شاشة الزبون. اطلب منه مسحه بهاتفه ثم تفعيل بطاقة العضوية بالبصمة.</p>
          : <><img src={qrImage} alt="رمز تسجيل العضوية" width={220} height={220} /><p>يمسحه الزبون بهاتفه ثم يفعّل بطاقة العضوية بالبصمة.</p></>}
        <div>
          <button type="button" onClick={() => void startQr()}>إعادة التوليد</button>
          <button type="button" onClick={() => { setQrImage(""); setQrToken(""); }}>إغلاق</button>
        </div>
      </div>
    </div>
  ) : null;

  // العضوية الذكية ملغاة (المالك 25 ديسمبر 2026): لا بطاقة ولا حسابات هنا. يبقى استثناء المدير وحده، لأنه طريق الحفظ دون تحقق.
  if (!smartMembership.enabled) {
    if (!canExcept && !exceptionPending) return null;
    return (
      <section className="membership-compact" aria-label="استثناء التحقق">
        {canExcept ? <label className="membership-exception"><input type="checkbox" disabled={exceptionLocked} checked={withoutMembership} onChange={(event) => { const next = event.target.checked; if (next && !window.confirm("سيتم تسجيل الزبون بدون تحقق من رقمه. هل تؤكد هذا الاستثناء؟")) return; setWithoutMembership(next); onException?.(next); }} /><span>تسجيل الزبون بدون تحقق واتساب</span></label> : null}
        {exceptionPending ? <p>مسجّل باستثناء بانتظار موافقة المدير العام.</p> : null}
        {exceptionPending && canApproveException ? <button type="button" onClick={() => void fetch(`/api/customers/${customerId}/membership/exception/approve`, { method: "POST", credentials: "same-origin", headers: deviceHeaders(session) }).then((response) => { if (response.ok) setExceptionPending(false); })}>موافقة المدير العام</button> : null}
        {notice ? <p role="status">{notice}</p> : null}
      </section>
    );
  }

  if (!customerId) {
    return (
      <section className="membership-compact" aria-label="العضوية الذكية">
        <strong>العضوية الذكية</strong>
        <span>{pendingEnrollment || scannedIdentity ? "بانتظار الحفظ" : "غير مرتبطة"}</span>
        {pendingEnrollment ? <p>تم التحقق بنجاح</p> : scannedIdentity ? <p>البطاقة الممسوحة تُربط بالزبون عند الحفظ.</p> : <p>{hideCard ? "يتحقق الزبون برسالة واتساب." : "يمكن تسجيل العضوية قبل حفظ الزبون."}</p>}
        <div className="membership-register-row">
          {hideCard ? null : <button type="button" onClick={() => void startQr()}>{enrollLabel}</button>}
          <label><span>مفتاح التعريف</span><input aria-label="مفتاح التعريف" readOnly value={shownIdentity} /></label>
          {canExcept ? <label className="membership-exception"><input type="checkbox" disabled={exceptionLocked} checked={withoutMembership} onChange={(event) => { const next = event.target.checked; if (next && !window.confirm("سيتم تسجيل الزبون بدون تعريف إلكتروني. هل تؤكد هذا الاستثناء؟")) return; setWithoutMembership(next); onException?.(next); }} /><span>تسجيل الزبون بدون تعريف إلكتروني</span></label> : null}
        </div>
        {qrError ? <p className="form-error" role="status">{qrError}</p> : null}
        {notice ? <p role="status">{notice}</p> : null}
        {dialog}
      </section>
    );
  }

  const providers = summary?.providers ?? [];
  const accounts = summary?.accounts ?? [];
  const linked = providers.length > 0 || accounts.length > 0;

  return (
    <section className={`membership-compact${linked ? " is-linked" : ""}`} aria-label="العضوية الذكية">
      <strong>العضوية الذكية</strong>
      <span>{linked ? "مرتبطة" : "غير مرتبطة"}</span>
      {linked ? <span className="membership-count">{accounts.length > 1 ? `${accounts.length} حسابات` : "حساب واحد"}</span> : null}
      {accounts.length > 0 ? (
        <ul className="membership-accounts" aria-label="الحسابات المرتبطة">
          {accounts.map((account) => (
            <li key={account.identityId}>
              <em className={`membership-provider is-${account.provider.toLowerCase()}`}>{account.provider === "Wallet" ? "بطاقة عضوية" : `${account.provider} (طريقة قديمة متوقفة)`}</em>
              <span className="membership-account-name" dir="ltr">{account.display}</span>
              <small>رُبط {account.linkedAtUtc ? formatDateTime(account.linkedAtUtc) : "—"} · آخر استعمال {account.lastAuthenticatedAtUtc ? formatDateTime(account.lastAuthenticatedAtUtc) : "—"}</small>
              {canUnlink ? <button type="button" onClick={() => void unlinkAccount(account)}>إلغاء الربط</button> : null}
            </li>
          ))}
        </ul>
      ) : null}
      <div className="membership-register-row">
        {hideCard ? null : <button type="button" onClick={() => void startQr()}>{linked ? "ربط بطاقة أخرى" : enrollLabel}</button>}
        <label><span>مفتاح التعريف</span><input aria-label="مفتاح التعريف" readOnly value={shownIdentity} /></label>
        {canExcept ? <label className="membership-exception"><input type="checkbox" disabled={exceptionLocked} checked={withoutMembership} onChange={(event) => { const next = event.target.checked; if (next && !window.confirm("سيتم تسجيل الزبون بدون تعريف إلكتروني. هل تؤكد هذا الاستثناء؟")) return; setWithoutMembership(next); onException?.(next); }} /><span>تسجيل الزبون بدون تعريف إلكتروني</span></label> : null}
      </div>
      {qrError ? <p className="form-error" role="status">{qrError}</p> : null}
      {linked ? <button type="button" onClick={() => setOpen((value) => !value)}>إدارة العضوية</button> : null}
      {open && linked ? (
        <div className="membership-compact-actions">
          <p>الجلسات النشطة: {summary?.activeSessions ?? 0}</p>
          <p>آخر تعرف ناجح: {summary?.lastVerifiedAtUtc ? formatDateTime(summary.lastVerifiedAtUtc) : "—"}</p>
          <button type="button" onClick={() => void revoke()}>إلغاء الجلسات</button>
          {canUnlink ? <button type="button" onClick={() => void unlink()}>إلغاء كل الحسابات</button> : null}
        </div>
      ) : null}
      {exceptionPending ? <p>مسجّل باستثناء بانتظار موافقة المدير العام.</p> : null}
      {exceptionPending && canApproveException ? <button type="button" onClick={() => void fetch(`/api/customers/${customerId}/membership/exception/approve`, { method: "POST", credentials: "same-origin", headers: deviceHeaders(session) }).then((response) => { if (response.ok) setExceptionPending(false); })}>موافقة المدير العام</button> : null}
      {notice ? <p role="status">{notice}</p> : null}
      {dialog}
    </section>
  );
}
