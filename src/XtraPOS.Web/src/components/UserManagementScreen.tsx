import { useEffect, useMemo, useRef, useState } from "react";
import { createUserClient, type ManagedUser, type ManagedUserPermissions, type UserAdminCatalog, type UserDraft, type UserQuery } from "../api/users";
import { distinctBy } from "../distinct";
import { AttendanceError, createAttendanceClient, type StaffPay } from "../api/attendance";
import type { DeviceSession } from "../types/setup";
import { FloatingFilters } from "./FloatingFilters";
import { ScreenHeader } from "./ScreenHeader";
import { createPayrollClient } from "../api/payroll";
import { StaffPayDialog, payText } from "./StaffPayDialog";
import { formatDateTime } from "../dateFormat";
import { WaitingText } from "./Waiting";

interface UserManagementScreenProps {
  session: DeviceSession;
  onHome: () => void;
  onBack: () => void;
}

interface Secret {
  username: string;
  fullName: string;
  password: string;
}

const emptyQuery: UserQuery = { search: "", active: "", role: "", branchId: "" };

function emptyDraft(catalog: UserAdminCatalog | null): UserDraft {
  return {
    fullName: "",
    employeeNumber: "",
    username: "",
    mobilePhone: "",
    roleCode: "User",
    // محل سحابي بأكثر من فرع: صاحبه يختار فرع الموظف بنفسه.
    branchIds: catalog?.chooseBranches && catalog.branches.length > 1 ? [] : catalog?.branches.map((branch) => branch.branchId) ?? [],
    isActive: true,
    passwordMode: "auto",
    password: "",
  };
}

function formatLogin(value: string | null) {
  if (!value) {
    return "—";
  }
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) {
    return "—";
  }
  return formatDateTime(date);
}

export function TemporaryPasswordDialog({ secret, onClose }: { secret: Secret; onClose: () => void }) {
  const [copied, setCopied] = useState(false);

  async function copy() {
    await navigator.clipboard.writeText(secret.password);
    setCopied(true);
  }

  return (
    <div className="modal-backdrop" role="presentation">
      <div className="modal-card" role="dialog" aria-modal="true" aria-labelledby="temp-password-title">
        <h2 id="temp-password-title">تم إنشاء كلمة مرور مؤقتة</h2>
        <p>تظهر كلمة المرور هذه مرة واحدة. بعد الإغلاق لا يمكن استرجاعها.</p>
        <dl className="details">
          <div>
            <dt>اسم المستخدم</dt>
            <dd>{secret.username}</dd>
          </div>
          <div>
            <dt>اسم الموظف</dt>
            <dd>{secret.fullName}</dd>
          </div>
          <div>
            <dt>كلمة المرور المؤقتة</dt>
            <dd className="secret-password">{secret.password}</dd>
          </div>
        </dl>
        <div className="action-row">
          <button className="nav-button" type="button" onClick={() => void copy()}>
            {copied ? "تم النسخ" : "نسخ كلمة المرور"}
          </button>
          <button className="primary-button" type="button" onClick={onClose}>
            إغلاق
          </button>
        </div>
      </div>
    </div>
  );
}

export function UserManagementScreen({ session, onBack }: UserManagementScreenProps) {
  const client = useMemo(() => createUserClient(session), [session]);
  const [catalog, setCatalog] = useState<UserAdminCatalog | null>(null);
  const [query, setQuery] = useState<UserQuery>(emptyQuery);
  const [applied, setApplied] = useState<UserQuery>(emptyQuery);
  // تجدد الجلسة يعيد تحميل القائمة: بالبحث المعروض نفسه، لا بكل الموظفين.
  const shown = useRef<UserQuery>(emptyQuery);
  const [users, setUsers] = useState<ManagedUser[]>([]);
  const [count, setCount] = useState(0);
  const [pending, setPending] = useState(false);
  const [message, setMessage] = useState("");
  const [panel, setPanel] = useState<"create" | "edit" | "role" | "branches" | "reset" | "view" | null>(null);
  const [selected, setSelected] = useState<ManagedUser | null>(null);
  const [draft, setDraft] = useState<UserDraft>(emptyDraft(null));
  const [secret, setSecret] = useState<Secret | null>(null);
  const [confirmedReset, setConfirmedReset] = useState(false);
  const attendance = useMemo(() => createAttendanceClient(session), [session]);
  const payroll = useMemo(() => createPayrollClient(session), [session]);
  // «طبيعة العمل»: للمدير وحده. null = لا يحق له أو لم تصل بعد، فلا تظهر.
  const [pay, setPay] = useState<StaffPay | null>(null);
  const [payFor, setPayFor] = useState<{ userId: string; fullName: string } | null>(null);
  const [rights, setRights] = useState<{ user: ManagedUser; data: ManagedUserPermissions | null; error: string; saving: string } | null>(null);

  async function load(next = applied) {
    setPending(true);
    setMessage("");
    try {
      const [nextCatalog, page] = await Promise.all([client.catalog(), client.list(next)]);
      setCatalog(nextCatalog);
      setUsers(page.users);
      setCount(page.count);
    } catch (error) {
      setMessage(error instanceof Error ? error.message : "تعذر عرض المستخدمين.");
    } finally {
      setPending(false);
    }
  }

  useEffect(() => {
    let cancelled = false;
    const handle = window.setTimeout(() => {
      void (async () => {
        setPending(true);
        setMessage("");
        try {
          const [nextCatalog, page] = await Promise.all([client.catalog(), client.list(shown.current)]);
          if (!cancelled) {
            setCatalog(nextCatalog);
            setUsers(page.users);
            setCount(page.count);
          }
        } catch (error) {
          if (!cancelled) {
            setMessage(error instanceof Error ? error.message : "تعذر عرض المستخدمين.");
          }
        } finally {
          if (!cancelled) {
            setPending(false);
          }
        }
      })();
    }, 0);
    return () => {
      cancelled = true;
      window.clearTimeout(handle);
    };
  }, [client]);

  useEffect(() => {
    let cancelled = false;
    void attendance.pay().then((loaded) => {
      if (!cancelled && Array.isArray(loaded.staff)) setPay(loaded);
    }).catch((error: unknown) => {
      if (!cancelled && !(error instanceof AttendanceError && error.status === 403)) setMessage("تعذر تحميل طبيعة العمل. أعد فتح الشاشة.");
    });
    return () => {
      cancelled = true;
    };
  }, [attendance]);

  const payOf = (userId: string) => payText(pay?.staff.find((entry) => entry.employeeId === userId)?.current ?? null);
  const openPay = pay ? (user: ManagedUser) => setPayFor(user) : undefined;

  function openCreate() {
    setSelected(null);
    setDraft(emptyDraft(catalog));
    setPanel("create");
    setMessage("");
  }

  function openUser(user: ManagedUser, next: "view" | "edit" | "role" | "branches" | "reset") {
    setSelected(user);
    setDraft({
      fullName: user.fullName,
      employeeNumber: user.employeeNumber ?? "",
      username: user.username,
      mobilePhone: user.mobilePhone ?? "",
      roleCode: user.roleCode ?? "User",
      branchIds: user.branches.map((branch) => branch.branchId),
      isActive: user.isActive,
      passwordMode: "auto",
      password: "",
    });
    setConfirmedReset(false);
    setPanel(next);
    setMessage("");
  }

  async function submitCreate() {
    setPending(true);
    setMessage("");
    try {
      const result = await client.create(draft);
      setPanel(null);
      setSecret({
        username: result.user?.username ?? draft.username,
        fullName: result.user?.fullName ?? draft.fullName,
        password: result.temporaryPassword,
      });
      await load();
    } catch (error) {
      setMessage(error instanceof Error ? error.message : "تعذر إضافة المستخدم.");
    } finally {
      setPending(false);
    }
  }

  async function submitEdit() {
    if (!selected) {
      return;
    }
    setPending(true);
    setMessage("");
    try {
      await client.update(selected.userId, {
        ...draft,
        // غير المعدّل لا يُرسل: القائمة بلا إنترنت من نسخة الفرع، وليس فيها أرقام الموبايل.
        mobilePhone: (draft.mobilePhone ?? "") === (selected.mobilePhone ?? "") ? undefined : draft.mobilePhone,
      });
      // النافذة تُغلق بعد تحديث القائمة: لا تتبدل الصفوف تحت يد المستخدم.
      await load();
      setPanel(null);
    } catch (error) {
      setMessage(error instanceof Error ? error.message : "تعذر تعديل المستخدم.");
    } finally {
      setPending(false);
    }
  }

  async function submitActive(user: ManagedUser) {
    setPending(true);
    setMessage("");
    try {
      await client.setActive(user.userId, !user.isActive);
      setPanel(null);
      await load();
    } catch (error) {
      setMessage(error instanceof Error ? error.message : "تعذر تغيير حالة المستخدم.");
    } finally {
      setPending(false);
    }
  }

  async function submitRole() {
    if (!selected) {
      return;
    }
    setPending(true);
    setMessage("");
    try {
      await client.setRole(selected.userId, draft.roleCode);
      await load();
      setPanel(null);
    } catch (error) {
      setMessage(error instanceof Error ? error.message : "تعذر تغيير الدور.");
    } finally {
      setPending(false);
    }
  }

  async function submitBranches() {
    if (!selected) {
      return;
    }
    setPending(true);
    setMessage("");
    try {
      await client.setBranches(selected.userId, draft.branchIds);
      await load();
      setPanel(null);
    } catch (error) {
      setMessage(error instanceof Error ? error.message : "تعذر تغيير الفروع.");
    } finally {
      setPending(false);
    }
  }

  async function submitReset() {
    if (!selected || !confirmedReset) {
      setMessage("يلزم تأكيد المسؤول قبل إعادة التعيين.");
      return;
    }
    setPending(true);
    setMessage("");
    try {
      const result = await client.resetPassword(selected.userId, draft.passwordMode, draft.password);
      setPanel(null);
      setConfirmedReset(false);
      setSecret({
        username: result.user?.username ?? selected.username,
        fullName: result.user?.fullName ?? selected.fullName,
        password: result.temporaryPassword,
      });
      await load();
    } catch (error) {
      setMessage(error instanceof Error ? error.message : "تعذر إعادة تعيين كلمة المرور.");
    } finally {
      setPending(false);
    }
  }

  async function openPermissions(user: ManagedUser) {
    setRights({ user, data: null, error: "", saving: "" });
    try {
      const data = await client.permissions(user.userId);
      setRights((current) => (current?.user.userId === user.userId ? { ...current, data } : current));
    } catch (error) {
      const text = error instanceof Error ? error.message : "تعذر تحميل صلاحيات الموظف.";
      setRights((current) => (current?.user.userId === user.userId ? { ...current, error: text } : current));
    }
  }

  async function togglePermission(code: string, isGranted: boolean) {
    if (!rights) {
      return;
    }
    const userId = rights.user.userId;
    setRights({ ...rights, error: "", saving: code });
    try {
      const data = await client.setPermission(userId, code, isGranted);
      setRights((current) => (current?.user.userId === userId ? { ...current, data, saving: "" } : current));
    } catch (error) {
      const text = error instanceof Error ? error.message : "تعذر حفظ الصلاحية.";
      setRights((current) => (current?.user.userId === userId ? { ...current, error: text, saving: "" } : current));
    }
  }

  function toggleBranch(branchId: string) {
    setDraft((current) => ({
      ...current,
      branchIds: current.branchIds.includes(branchId)
        ? current.branchIds.filter((id) => id !== branchId)
        : [...current.branchIds, branchId],
    }));
  }

  const canManage = catalog?.canManage === true;
  const canReset = catalog?.canReset === true;

  return (
    <section className="card user-screen">
      <ScreenHeader title="إدارة المستخدمين" onBack={onBack} />
      <p className="form-notice">
        {catalog?.authority === "Central"
          ? "الحفظ يتم في الإدارة المركزية، ثم تُحدَّث نسخة هذا الفرع."
          : "هذا الفرع يدير المستخدمين محلياً."}
      </p>
      <FloatingFilters
        className="user-filters"
        active={!!query.active || !!query.role || !!query.branchId}
        resetKey={JSON.stringify(applied)}
        onSubmit={() => {
          setApplied(query);
          shown.current = query;
          void load(query);
        }}
        main={
          <input
            aria-label="بحث"
            placeholder="بحث بالاسم أو رقم الموظف أو اسم المستخدم"
            value={query.search}
            onChange={(event) => setQuery({ ...query, search: event.target.value })}
          />
        }
      >
        <select aria-label="الحالة" value={query.active} onChange={(event) => setQuery({ ...query, active: event.target.value as UserQuery["active"] })}>
          <option value="">كل الحالات</option>
          <option value="active">فعال</option>
          <option value="inactive">غير فعال</option>
        </select>
        <select aria-label="الدور" value={query.role} onChange={(event) => setQuery({ ...query, role: event.target.value })}>
          <option value="">كل الأدوار</option>
          {distinctBy(catalog?.roles, (role) => role.roleName).map((role) => (
            <option key={role.roleCode} value={role.roleCode}>{role.roleName}</option>
          ))}
        </select>
        <select aria-label="الفرع" value={query.branchId} onChange={(event) => setQuery({ ...query, branchId: event.target.value })}>
          <option value="">كل الفروع</option>
          {distinctBy(catalog?.branches, (branch) => branch.branchName).map((branch) => (
            <option key={branch.branchId} value={branch.branchId}>{branch.branchName}</option>
          ))}
        </select>
        <button className="nav-button floating-wide" type="submit" disabled={pending}>بحث</button>
      </FloatingFilters>
      <div className="user-toolbar">
        <strong>{count} مستخدم</strong>
        {canManage ? (
          <button className="nav-button" type="button" onClick={openCreate}>إضافة مستخدم</button>
        ) : null}
      </div>
      {pay?.missing.length ? (
        <div className="staff-pay-missing" role="note">
          <span>موظفون يعملون بلا «طبيعة عمل». حدّدها لهم لتُحسب رواتبهم من الدوام في تقرير الربح والخسارة:</span>
          {pay.missing.map((entry) => (
            <button className="nav-button" type="button" key={entry.employeeId} onClick={() => setPayFor({ userId: entry.employeeId, fullName: entry.employeeName })}>{entry.employeeName}</button>
          ))}
        </div>
      ) : null}
      {message && !panel ? <p className="form-error" role="alert">{message}</p> : null}
      <div className="user-scroll">
        <div className="user-table-wrap">
          <table className="user-table">
            <thead>
              <tr>
                <th>الاسم</th>
                <th>رقم الموظف</th>
                <th>اسم المستخدم</th>
                <th>الدور</th>
                {pay ? <th>طبيعة العمل</th> : null}
                <th>الحالة</th>
                <th>الفروع المسموحة</th>
                <th>يحتاج تغيير كلمة المرور؟</th>
                <th>آخر دخول</th>
                <th>إجراءات</th>
              </tr>
            </thead>
            <tbody>
              {users.map((user) => (
                <tr key={user.userId}>
                  <td>{user.fullName}</td>
                  <td>{user.employeeNumber || "—"}</td>
                  <td>{user.username}</td>
                  <td>{user.roleName || "—"}</td>
                  {pay ? <td className="staff-pay-cell">{payOf(user.userId)}</td> : null}
                  <td>{user.isActive ? "فعال" : "غير فعال"}</td>
                  <td>{user.branches.map((branch) => branch.branchName).join("، ") || "—"}</td>
                  <td>{user.mustChangePassword ? "نعم" : "لا"}</td>
                  <td>{formatLogin(user.lastLoginAt)}</td>
                  <td><UserActions user={user} canManage={canManage} canReset={canReset} pending={pending} onOpen={openUser} onActive={(item) => void submitActive(item)} onPermissions={(item) => void openPermissions(item)} onPay={openPay} /></td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
        <div className="user-cards">
          {users.map((user) => (
            <article className="user-card" key={user.userId}>
              <h2>{user.fullName}</h2>
              <dl>
                <div><dt>رقم الموظف</dt><dd>{user.employeeNumber || "—"}</dd></div>
                <div><dt>اسم المستخدم</dt><dd>{user.username}</dd></div>
                <div><dt>الدور</dt><dd>{user.roleName || "—"}</dd></div>
                {pay ? <div><dt>طبيعة العمل</dt><dd>{payOf(user.userId)}</dd></div> : null}
                <div><dt>الحالة</dt><dd>{user.isActive ? "فعال" : "غير فعال"}</dd></div>
                <div><dt>الفروع المسموحة</dt><dd>{user.branches.map((branch) => branch.branchName).join("، ") || "—"}</dd></div>
                <div><dt>يحتاج تغيير كلمة المرور؟</dt><dd>{user.mustChangePassword ? "نعم" : "لا"}</dd></div>
                <div><dt>آخر دخول</dt><dd>{formatLogin(user.lastLoginAt)}</dd></div>
              </dl>
              <UserActions user={user} canManage={canManage} canReset={canReset} pending={pending} onOpen={openUser} onActive={(item) => void submitActive(item)} onPermissions={(item) => void openPermissions(item)} onPay={openPay} />
            </article>
          ))}
        </div>
      </div>
      {panel ? (
        <UserPanel
          panel={panel}
          draft={draft}
          catalog={catalog}
          selected={selected}
          pending={pending}
          confirmedReset={confirmedReset}
          message={message}
          onDraft={setDraft}
          onToggleBranch={toggleBranch}
          onConfirmReset={setConfirmedReset}
          onClose={() => {
            setPanel(null);
            setMessage("");
          }}
          onCreate={() => void submitCreate()}
          onEdit={() => void submitEdit()}
          onRole={() => void submitRole()}
          onBranches={() => void submitBranches()}
          onReset={() => void submitReset()}
        />
      ) : null}
      {pay && payFor ? (
        <StaffPayDialog
          key={payFor.userId}
          employee={payFor}
          pay={pay}
          payroll={payroll}
          onSave={async (input) => {
            setPay(await attendance.savePay(payFor.userId, input));
            setPayFor(null);
          }}
          onClose={() => setPayFor(null)}
        />
      ) : null}
      {rights ? (
        <UserPermissionsDialog
          user={rights.user}
          data={rights.data}
          error={rights.error}
          saving={rights.saving}
          canManage={canManage}
          onToggle={(code, value) => void togglePermission(code, value)}
          onClose={() => setRights(null)}
        />
      ) : null}
      {secret ? <TemporaryPasswordDialog secret={secret} onClose={() => setSecret(null)} /> : null}
    </section>
  );
}

function UserActions({
  user,
  canManage,
  canReset,
  pending,
  onOpen,
  onActive,
  onPermissions,
  onPay,
}: {
  user: ManagedUser;
  canManage: boolean;
  canReset: boolean;
  pending: boolean;
  onOpen: (user: ManagedUser, panel: "view" | "edit" | "role" | "branches" | "reset") => void;
  onActive: (user: ManagedUser) => void;
  onPermissions: (user: ManagedUser) => void;
  onPay?: (user: ManagedUser) => void;
}) {
  return (
    <div className="action-row">
      <button className="nav-button" type="button" disabled={pending} onClick={() => onOpen(user, "view")}>عرض</button>
      {canManage ? <button className="nav-button" type="button" disabled={pending} onClick={() => onOpen(user, "edit")}>تعديل</button> : null}
      {canManage ? (
        <button className="nav-button" type="button" disabled={pending} onClick={() => onActive(user)}>
          {user.isActive ? "إيقاف" : "تفعيل"}
        </button>
      ) : null}
      {canReset ? <button className="nav-button" type="button" disabled={pending} onClick={() => onOpen(user, "reset")}>إعادة تعيين كلمة المرور</button> : null}
      {canManage ? <button className="nav-button" type="button" disabled={pending} onClick={() => onOpen(user, "branches")}>إدارة الفروع</button> : null}
      {canManage ? <button className="nav-button" type="button" disabled={pending} onClick={() => onOpen(user, "role")}>إدارة الدور</button> : null}
      <button className="nav-button" type="button" disabled={pending} onClick={() => onPermissions(user)}>صلاحيات</button>
      {onPay ? <button className="nav-button" type="button" disabled={pending} onClick={() => onPay(user)}>طبيعة العمل</button> : null}
    </div>
  );
}

function UserPanel({
  panel,
  draft,
  catalog,
  selected,
  pending,
  confirmedReset,
  message,
  onDraft,
  onToggleBranch,
  onConfirmReset,
  onClose,
  onCreate,
  onEdit,
  onRole,
  onBranches,
  onReset,
}: {
  panel: "create" | "edit" | "role" | "branches" | "reset" | "view";
  draft: UserDraft;
  catalog: UserAdminCatalog | null;
  selected: ManagedUser | null;
  pending: boolean;
  confirmedReset: boolean;
  message: string;
  onDraft: (draft: UserDraft) => void;
  onToggleBranch: (branchId: string) => void;
  onConfirmReset: (value: boolean) => void;
  onClose: () => void;
  onCreate: () => void;
  onEdit: () => void;
  onRole: () => void;
  onBranches: () => void;
  onReset: () => void;
}) {
  const title = panel === "create" ? "إضافة مستخدم"
    : panel === "edit" ? "تعديل مستخدم"
      : panel === "role" ? "إدارة الدور"
        : panel === "branches" ? "إدارة الفروع"
          : panel === "reset" ? "إعادة تعيين كلمة المرور"
            : "عرض المستخدم";

  return (
    <div className="modal-backdrop" role="presentation">
      <div className="modal-card" role="dialog" aria-modal="true" aria-labelledby="user-panel-title">
        <h2 id="user-panel-title">{title}</h2>
        {/* المالك 30 ديسمبر 2026: كلمة مرور حُفظت لموظفة أخرى لأن النافذة لم تذكر صاحبها. */}
        {selected && panel !== "create" && panel !== "view" ? (
          <p className="user-panel-who">الموظف: <strong>{selected.fullName}</strong>{selected.isActive ? "" : " (غير فعال)"}</p>
        ) : null}
        {panel === "view" && selected ? (
          <dl className="details">
            <div><dt>الاسم</dt><dd>{selected.fullName}</dd></div>
            <div><dt>رقم الموظف</dt><dd>{selected.employeeNumber || "—"}</dd></div>
            <div><dt>اسم المستخدم</dt><dd>{selected.username}</dd></div>
            <div><dt>رقم الموبايل</dt><dd dir="ltr">{selected.mobilePhone || "—"}</dd></div>
            <div><dt>الدور</dt><dd>{selected.roleName || "—"}</dd></div>
            <div><dt>الحالة</dt><dd>{selected.isActive ? "فعال" : "غير فعال"}</dd></div>
            <div><dt>الفروع المسموحة</dt><dd>{selected.branches.map((branch) => branch.branchName).join("، ") || "—"}</dd></div>
            <div><dt>يحتاج تغيير كلمة المرور؟</dt><dd>{selected.mustChangePassword ? "نعم" : "لا"}</dd></div>
            <div><dt>آخر دخول</dt><dd>{formatLogin(selected.lastLoginAt)}</dd></div>
          </dl>
        ) : null}
        {panel === "create" || panel === "edit" ? (
          <div className="user-form">
            <label>الاسم الكامل<input value={draft.fullName} onChange={(event) => onDraft({ ...draft, fullName: event.target.value })} /></label>
            <label>رقم الموظف<input value={draft.employeeNumber} onChange={(event) => onDraft({ ...draft, employeeNumber: event.target.value })} /></label>
            <label>اسم المستخدم<input value={draft.username} onChange={(event) => onDraft({ ...draft, username: event.target.value })} /></label>
            {catalog?.authority === "Central" ? (
              <label>رقم الموبايل (للدخول برسالة واتساب)<input dir="ltr" inputMode="tel" value={draft.mobilePhone ?? ""} placeholder="0591234567" onChange={(event) => onDraft({ ...draft, mobilePhone: event.target.value })} /></label>
            ) : null}
            {panel === "create" ? (
              <>
                <label>الدور
                  <select value={draft.roleCode} onChange={(event) => onDraft({ ...draft, roleCode: event.target.value })}>
                    {distinctBy(catalog?.roles, (role) => role.roleCode).map((role) => <option key={role.roleCode} value={role.roleCode}>{role.roleName}</option>)}
                  </select>
                </label>
                {catalog?.chooseBranches ? (
                  <fieldset>
                    <legend>يعمل في</legend>
                    <BranchChecks branches={catalog.branches} chosen={draft.branchIds} onToggle={onToggleBranch} onChange={(branchIds) => onDraft({ ...draft, branchIds })} />
                  </fieldset>
                ) : <p>المستخدم الجديد يحصل على صلاحية كل الفروع الحالية، وأي فرع أو جهاز يُعد لاحقاً يمنح كل المستخدمين النشطين نفس الصلاحية عليه.</p>}
                <label className="check-line">
                  <input type="checkbox" checked={draft.isActive} onChange={(event) => onDraft({ ...draft, isActive: event.target.checked })} />
                  فعال
                </label>
                <fieldset>
                  <legend>كلمة المرور المؤقتة</legend>
                  <label className="check-line">
                    <input type="radio" name="password-mode" checked={draft.passwordMode === "auto"} onChange={() => onDraft({ ...draft, passwordMode: "auto", password: "" })} />
                    إنشاء كلمة مرور مؤقتة تلقائياً
                  </label>
                  <label className="check-line">
                    <input type="radio" name="password-mode" checked={draft.passwordMode === "manual"} onChange={() => onDraft({ ...draft, passwordMode: "manual" })} />
                    إدخال كلمة مرور مؤقتة يدوياً
                  </label>
                  {draft.passwordMode === "manual" ? (
                    <input aria-label="كلمة المرور المؤقتة" type="password" value={draft.password} onChange={(event) => onDraft({ ...draft, password: event.target.value })} />
                  ) : null}
                </fieldset>
              </>
            ) : null}
          </div>
        ) : null}
        {panel === "role" ? (
          <label>الدور
            <select value={draft.roleCode} onChange={(event) => onDraft({ ...draft, roleCode: event.target.value })}>
              {distinctBy(catalog?.roles, (role) => role.roleCode).map((role) => <option key={role.roleCode} value={role.roleCode}>{role.roleName}</option>)}
            </select>
          </label>
        ) : null}
        {panel === "branches" ? (
          <fieldset>
            <legend>الفروع المسموح بها</legend>
            <BranchChecks branches={distinctBy(catalog?.branches, (branch) => branch.branchName)} chosen={draft.branchIds} onToggle={onToggleBranch} onChange={(branchIds) => onDraft({ ...draft, branchIds })} />
          </fieldset>
        ) : null}
        {panel === "reset" ? (
          <div className="user-form">
            <p>لن يتغير الدور أو الفروع أو حالة التفعيل. سيُطلب من المستخدم تغيير كلمة المرور عند الدخول.</p>
            <label className="check-line">
              <input type="radio" name="reset-mode" checked={draft.passwordMode === "auto"} onChange={() => onDraft({ ...draft, passwordMode: "auto", password: "" })} />
              إنشاء كلمة مرور مؤقتة تلقائياً
            </label>
            <label className="check-line">
              <input type="radio" name="reset-mode" checked={draft.passwordMode === "manual"} onChange={() => onDraft({ ...draft, passwordMode: "manual" })} />
              إدخال كلمة مرور مؤقتة يدوياً
            </label>
            {draft.passwordMode === "manual" ? (
              <input aria-label="كلمة المرور المؤقتة" type="password" value={draft.password} onChange={(event) => onDraft({ ...draft, password: event.target.value })} />
            ) : null}
            <label className="check-line">
              <input type="checkbox" checked={confirmedReset} onChange={(event) => onConfirmReset(event.target.checked)} />
              أؤكد إعادة تعيين كلمة مرور {selected?.fullName}
            </label>
          </div>
        ) : null}
        {message ? <p className="form-error" role="alert">{message}</p> : null}
        <div className="action-row">
          {panel === "create" ? <button className="primary-button" type="button" disabled={pending} onClick={onCreate}>حفظ</button> : null}
          {panel === "edit" ? <button className="primary-button" type="button" disabled={pending} onClick={onEdit}>حفظ</button> : null}
          {panel === "role" ? <button className="primary-button" type="button" disabled={pending} onClick={onRole}>حفظ الدور</button> : null}
          {panel === "branches" ? <button className="primary-button" type="button" disabled={pending} onClick={onBranches}>حفظ الفروع</button> : null}
          {panel === "reset" ? <button className="primary-button" type="button" disabled={pending || !confirmedReset} onClick={onReset}>إعادة التعيين</button> : null}
          <button className="nav-button" type="button" onClick={onClose}>إغلاق</button>
        </div>
      </div>
    </div>
  );
}

// «صلاحيات» الموظف: تفعيل أو إلغاء كل صلاحية له وحده. الافتراضي يأتي من دوره.
function UserPermissionsDialog({
  user,
  data,
  error,
  saving,
  canManage,
  onToggle,
  onClose,
}: {
  user: ManagedUser;
  data: ManagedUserPermissions | null;
  error: string;
  saving: string;
  canManage: boolean;
  onToggle: (permissionCode: string, isGranted: boolean) => void;
  onClose: () => void;
}) {
  return (
    <div className="modal-backdrop" role="presentation">
      <div className="modal-card user-permissions" role="dialog" aria-modal="true" aria-labelledby="user-permissions-title">
        <h2 id="user-permissions-title">صلاحيات {user.fullName}</h2>
        <p>الدور: {user.roleName || "—"}</p>
        {!data && !error ? <WaitingText>جارٍ التحميل…</WaitingText> : null}
        {data ? (
          <ul className="user-permission-list">
            {data.permissions.map((permission) => (
              <li key={permission.permissionCode}>
                <div>
                  <strong>{permission.permissionName}</strong>
                  <small>
                    {permission.locked
                      ? "مدير النظام يملك كل الصلاحيات."
                      : permission.granted === permission.roleDefault
                        ? "حسب الدور"
                        : "مخصص لهذا الموظف"}
                  </small>
                </div>
                <span className={permission.granted ? "user-permission-state is-on" : "user-permission-state is-off"}>
                  {permission.granted ? "مفعّلة" : "غير مفعّلة"}
                </span>
                {canManage && !permission.locked ? (
                  <button
                    className={permission.granted ? "nav-button" : "primary-button"}
                    type="button"
                    disabled={saving !== ""}
                    onClick={() => onToggle(permission.permissionCode, !permission.granted)}
                  >
                    {saving === permission.permissionCode ? "جارٍ الحفظ…" : permission.granted ? "إلغاء التفعيل" : "تفعيل"}
                  </button>
                ) : null}
              </li>
            ))}
          </ul>
        ) : null}
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <div className="action-row">
          <button className="nav-button" type="button" onClick={onClose}>إغلاق</button>
        </div>
      </div>
    </div>
  );
}

/** خيارات الفروع، وفوقها «الكل» عند وجود أكثر من فرع (طلب المالك 30 ديسمبر 2026). */
function BranchChecks({ branches, chosen, onToggle, onChange }: {
  branches: { branchId: string; branchName: string }[];
  chosen: string[];
  onToggle: (branchId: string) => void;
  onChange: (branchIds: string[]) => void;
}) {
  const all = branches.every((branch) => chosen.includes(branch.branchId));
  const others = chosen.filter((id) => !branches.some((branch) => branch.branchId === id));
  return (
    <>
      {branches.length > 1 ? (
        <label className="check-line">
          <input type="checkbox" checked={all} onChange={() => onChange(all ? others : [...others, ...branches.map((branch) => branch.branchId)])} />
          <strong>الكل</strong>
        </label>
      ) : null}
      {branches.map((branch) => (
        <label className="check-line" key={branch.branchId}>
          <input type="checkbox" checked={chosen.includes(branch.branchId)} onChange={() => onToggle(branch.branchId)} />
          {branch.branchName}
        </label>
      ))}
    </>
  );
}
