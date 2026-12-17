import { useEffect, useState } from "react";
import { checkCurrentDeviceName, cleanDeviceName, renameCurrentDevice } from "../api/deviceAdmin";
import type { DeviceSession } from "../types/setup";
import { ScreenHeader } from "./ScreenHeader";

type Check =
  | { state: "idle" }
  | { state: "checking"; name: string }
  | { state: "available"; name: string }
  | { state: "taken"; name: string; message: string }
  | { state: "error"; name: string; message: string };

const MaxName = 100;

function errorText(error: unknown, fallback: string): string {
  return error instanceof Error ? error.message || fallback : fallback;
}

/**
 * «إعادة تسمية الجهاز» في الإعدادات (طلب المالك 17 ديسمبر 2026):
 * يكتب الاسم الجديد، يتحقق الخادم أنه غير مستخدم لجهاز آخر في نفس الفرع، ثم «حفظ».
 */
export function DeviceRenameScreen({
  session,
  currentName,
  context,
  onRenamed,
  onBack,
}: {
  session: DeviceSession;
  currentName: string;
  context?: string;
  onRenamed: (name: string) => void;
  onBack: () => void;
}) {
  const [savedName, setSavedName] = useState(currentName);
  const [name, setName] = useState(currentName);
  const [check, setCheck] = useState<Check>({ state: "idle" });
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState("");
  const [notice, setNotice] = useState("");

  const cleaned = cleanDeviceName(name);
  const unchanged = cleaned.toLowerCase() === cleanDeviceName(savedName).toLowerCase();

  useEffect(() => {
    if (!cleaned) {
      setCheck({ state: "idle" });
      return;
    }

    let cancelled = false;
    setCheck({ state: "checking", name: cleaned });
    const timer = window.setTimeout(() => {
      checkCurrentDeviceName(session, cleaned)
        .then((result) => {
          if (cancelled) return;
          setCheck(result.available
            ? { state: "available", name: cleaned }
            : { state: "taken", name: cleaned, message: result.message || "هذا الاسم مستخدم لجهاز آخر في نفس الفرع." });
        })
        .catch((caught: unknown) => {
          if (!cancelled) setCheck({ state: "error", name: cleaned, message: errorText(caught, "تعذر التحقق من الاسم.") });
        });
    }, 400);
    return () => {
      cancelled = true;
      window.clearTimeout(timer);
    };
  }, [cleaned, session]);

  const canSave = !saving && check.state === "available" && check.name === cleaned;

  const save = async () => {
    if (!canSave) return;
    setSaving(true);
    setError("");
    setNotice("");
    try {
      const result = await renameCurrentDevice(session, cleaned);
      const next = result.name || cleaned;
      setSavedName(next);
      setName(next);
      setNotice(`تم حفظ الاسم الجديد: ${next}`);
      onRenamed(next);
    } catch (caught) {
      setError(errorText(caught, "تعذر حفظ الاسم."));
    } finally {
      setSaving(false);
    }
  };

  return (
    <section className="card settings-screen">
      <ScreenHeader title="إعادة تسمية الجهاز" context={context} onBack={onBack} />
      <form className="form" onSubmit={(event) => { event.preventDefault(); void save(); }}>
        <p>
          الاسم الحالي: <strong data-testid="device-current-name">{savedName || "—"}</strong>
        </p>
        <label className="field">
          <span>الاسم الجديد</span>
          <input
            value={name}
            onChange={(event) => {
              setName(event.target.value);
              setNotice("");
              setError("");
            }}
            maxLength={MaxName}
            autoComplete="off"
            disabled={saving}
            aria-label="الاسم الجديد"
          />
        </label>
        {!cleaned ? <p className="field-error">اكتب اسم الجهاز.</p> : null}
        {cleaned && unchanged ? <p className="form-notice">هذا هو اسم الجهاز الحالي. «حفظ» يعيد نشره على المركز وكل النقاط.</p> : null}
        {check.state === "checking" ? <p className="form-notice">جارٍ التحقق من توفر الاسم…</p> : null}
        {check.state === "available" ? <p className="form-notice">✓ الاسم متاح.</p> : null}
        {check.state === "taken" || check.state === "error" ? <p className="form-error">{check.message}</p> : null}
        {error ? <p className="form-error">{error}</p> : null}
        {notice ? <p className="form-notice">{notice}</p> : null}
        <button className="primary-button" type="submit" disabled={!canSave}>
          {saving ? "جارٍ الحفظ…" : "حفظ"}
        </button>
        <button className="ghost-button" type="button" onClick={onBack}>رجوع</button>
      </form>
    </section>
  );
}
