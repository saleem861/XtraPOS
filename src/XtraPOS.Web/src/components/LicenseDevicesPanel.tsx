import QRCode from "qrcode";
import { useCallback, useEffect, useState } from "react";
import {
  createDeviceLinkQr,
  deviceLinkUrl,
  kindText,
  listAdminDevices,
  renameAdminDevice,
  renameBranchStation,
  resumeAdminDevice,
  sinceText,
  stopAdminDevice,
  type AdminDevice,
  type DeviceLinkQr,
} from "../api/deviceAdmin";
import type { DeviceSession } from "../types/setup";
import { WaitingText } from "./Waiting";

function errorText(error: unknown, fallback: string): string {
  return error instanceof Error ? error.message || fallback : fallback;
}

/**
 * «أجهزة الشركة» داخل شاشة الترخيص (طلب المالك 16 ديسمبر 2026، للمدير):
 * كل الموبايلات والحواسيب بأسمائها وفروعها، آخر موظف عمل على كل جهاز وأكثرهم عملاً عليه،
 * «إعادة تسمية»، «فصل» (لا يُفتح على الجهاز حتى «إعادة تشغيل»)، و«إضافة موبايل جديد» بـ QR:
 * يمسحه الموبايل ← يختار الفرع ← شاشة دخول الموظف.
 */
export function LicenseDevicesPanel({ session }: { session: DeviceSession }) {
  const [devices, setDevices] = useState<AdminDevice[] | null>(null);
  const [days, setDays] = useState(30);
  const [error, setError] = useState("");
  const [notice, setNotice] = useState("");
  const [busy, setBusy] = useState<number | "qr" | null>(null);
  const [editing, setEditing] = useState<{ key: string; name: string } | null>(null);
  const [confirmStop, setConfirmStop] = useState<number | null>(null);
  const [qr, setQr] = useState<{ link: DeviceLinkQr; image: string } | null>(null);

  const load = useCallback(async () => {
    try {
      const list = await listAdminDevices(session);
      setDevices(list.devices);
      setDays(list.activityDays);
      setError("");
    } catch (caught) {
      setError(errorText(caught, "تعذر قراءة أجهزة الشركة."));
    }
  }, [session]);

  useEffect(() => {
    void load();
  }, [load]);

  const act = async (posNumber: number, action: () => Promise<unknown>, done: string) => {
    setBusy(posNumber);
    setError("");
    setNotice("");
    try {
      await action();
      setNotice(done);
      setEditing(null);
      setConfirmStop(null);
      await load();
    } catch (caught) {
      setError(errorText(caught, "تعذر تنفيذ الطلب."));
    } finally {
      setBusy(null);
    }
  };

  const showQr = async () => {
    setBusy("qr");
    setError("");
    setNotice("");
    try {
      const link = await createDeviceLinkQr(session);
      const image = await QRCode.toDataURL(deviceLinkUrl(link), { margin: 1, width: 240 });
      setQr({ link, image });
    } catch (caught) {
      setError(errorText(caught, "تعذر إنشاء QR الربط."));
    } finally {
      setBusy(null);
    }
  };

  return (
    <div className="license-devices" data-testid="license-devices">
      <div className="license-devices-head">
        <h2 className="section-title">أجهزة الشركة</h2>
        <button type="button" className="primary-button" disabled={busy === "qr"} onClick={() => void showQr()}>
          {busy === "qr" ? "جاري التجهيز…" : "إضافة موبايل جديد"}
        </button>
      </div>

      {qr ? (
        <div className="license-join license-devices-qr" role="dialog" aria-label="QR إضافة موبايل جديد">
          <img className="license-qr" src={qr.image} alt="QR إضافة موبايل جديد" width={240} height={240} />
          <p className="vendor-muted">
            امسحه بكاميرا الموبايل الجديد: يختار الفرع، ثم تظهر شاشة دخول الموظف مباشرة. يصلح لموبايل واحد ولمدة 10 دقائق.
          </p>
          <div className="vendor-actions">
            <button type="button" className="ghost-button" disabled={busy === "qr"} onClick={() => void showQr()}>QR جديد</button>
            <button type="button" className="ghost-button" onClick={() => { setQr(null); void load(); }}>تم</button>
          </div>
        </div>
      ) : null}

      {notice ? <p className="form-notice" role="status">{notice}</p> : null}
      {error ? <p className="form-error" role="alert">{error}</p> : null}
      {!devices && !error ? <WaitingText className="form-notice">جاري التحميل…</WaitingText> : null}
      {devices && devices.length === 0 ? <p className="form-notice">لا توجد أجهزة مسجّلة بعد.</p> : null}

      {devices && devices.length > 0 ? (
        <ul className="license-device-list">
          {devices.map((device) => {
            const managed = device.managed !== false;
            const rowBusy = busy === device.posNumber;
            const key = managed ? `device-${device.posNumber}` : `station-${device.branchId}-${device.posNumber}`;
            const isEditing = editing?.key === key;
            return (
              <li key={key} className={`license-device${device.stopped ? " is-stopped" : ""}`} data-testid={key}>
                <div className="license-device-main">
                  {isEditing ? (
                    <form
                      className="license-device-rename"
                      onSubmit={(event) => {
                        event.preventDefault();
                        void act(
                          device.posNumber,
                          () => managed
                            ? renameAdminDevice(session, device.posNumber, editing.name)
                            : renameBranchStation(session, device.branchId, device.posNumber, editing.name),
                          "تم حفظ الاسم الجديد.");
                      }}
                    >
                      <input
                        aria-label="الاسم الجديد"
                        value={editing.name}
                        maxLength={100}
                        autoFocus
                        onChange={(event) => setEditing({ key, name: event.target.value })}
                      />
                      <button type="submit" className="primary-button" disabled={rowBusy || !editing.name.trim()}>حفظ</button>
                      <button type="button" className="ghost-button" disabled={rowBusy} onClick={() => setEditing(null)}>إلغاء</button>
                    </form>
                  ) : (
                    <p className="license-device-name">
                      <strong>{device.name}</strong>
                      <span className="license-device-tags">
                        {kindText(device)} · رقم {device.posNumber}
                        {device.branchName ? ` · ${device.branchName}` : ""}
                        {device.isCurrent ? " · هذا الجهاز" : ""}
                      </span>
                      {device.stopped ? <span className="license-device-badge">مفصول</span>
                        : device.setupPending ? <span className="license-device-badge">لم يكتمل إعداده</span> : null}
                    </p>
                  )}
                  <p className="license-device-users">
                    {device.lastUser ? (
                      <span>آخر مستخدم: <b>{device.lastUser.name}</b>{device.lastUser.at ? ` (${sinceText(device.lastUser.at)})` : ""}</span>
                    ) : (
                      <span className="vendor-muted">لم يعمل عليه أحد خلال {days} يوماً</span>
                    )}
                    {device.topUser && device.topUser.name !== device.lastUser?.name ? (
                      <span>الأكثر عملاً: <b>{device.topUser.name}</b> ({device.topUser.sales} عملية)</span>
                    ) : device.topUser ? (
                      <span>{device.topUser.sales} عملية خلال {days} يوماً</span>
                    ) : null}
                  </p>
                </div>
                {!managed && !isEditing ? (
                  <div className="vendor-actions license-device-actions">
                    <button type="button" className="ghost-button" disabled={rowBusy} onClick={() => { setConfirmStop(null); setEditing({ key, name: device.name }); }}>
                      إعادة تسمية
                    </button>
                    <p className="vendor-muted license-device-note">كاونتر الفرع الرئيسي: إيقافه من جهازه.</p>
                  </div>
                ) : !managed ? null : !isEditing ? (
                  <div className="vendor-actions license-device-actions">
                    <button type="button" className="ghost-button" disabled={rowBusy} onClick={() => { setConfirmStop(null); setEditing({ key, name: device.name }); }}>
                      إعادة تسمية
                    </button>
                    {device.stopped ? (
                      <button
                        type="button"
                        className="primary-button"
                        disabled={rowBusy}
                        onClick={() => void act(device.posNumber, () => resumeAdminDevice(session, device.posNumber), `عاد «${device.name}» للعمل.`)}
                      >
                        إعادة تشغيل
                      </button>
                    ) : device.isCurrent ? null : confirmStop === device.posNumber ? (
                      <>
                        <button
                          type="button"
                          className="danger-button"
                          disabled={rowBusy}
                          onClick={() => void act(device.posNumber, () => stopAdminDevice(session, device.posNumber), `فُصل «${device.name}»: لن يُفتح حتى تعيد تشغيله، ولا يُحسب من الترخيص.`)}
                        >
                          {rowBusy ? "جاري الفصل…" : "تأكيد الفصل"}
                        </button>
                        <button type="button" className="ghost-button" disabled={rowBusy} onClick={() => setConfirmStop(null)}>إلغاء</button>
                      </>
                    ) : (
                      <button type="button" className="danger-button" disabled={rowBusy} onClick={() => { setEditing(null); setConfirmStop(device.posNumber); }}>
                        فصل
                      </button>
                    )}
                  </div>
                ) : null}
              </li>
            );
          })}
        </ul>
      ) : null}
    </div>
  );
}
