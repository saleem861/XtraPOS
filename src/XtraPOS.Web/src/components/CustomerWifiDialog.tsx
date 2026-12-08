import { useEffect, useState } from "react";
import QRCode from "qrcode";
import { deviceHeaders } from "../api/client";
import { wifiQrText } from "../customerDisplay/customerDisplay";
import type { DeviceSession } from "../types/setup";
import "./purchases.css";

export interface CustomerWifi {
  ssid: string;
  password: string;
  security: string;
  visible: boolean;
  canManage: boolean;
}

export async function loadCustomerWifi(session: DeviceSession): Promise<CustomerWifi | null> {
  const response = await fetch("/api/pos/wifi", { credentials: "same-origin", headers: deviceHeaders(session) });
  if (!response.ok) return null;
  return await response.json() as CustomerWifi;
}

/** صورة رمز الشبكة، أو "" إن لم تكن ظاهرة أو لم تُعرَّف. */
export async function customerWifiQr(wifi: CustomerWifi | null): Promise<string> {
  if (!wifi?.visible || !wifi.ssid) return "";
  return QRCode.toDataURL(wifiQrText(wifi.ssid, wifi.password, wifi.security), { margin: 1, width: 280 });
}

/** م4: نافذة «إنترنت» في شاشة البيع: اختيار الشبكة وكلمة المرور، ثم إظهار الرمز على شاشة الزبون أو إخفاؤه. */
export function CustomerWifiDialog({ session, current, onSaved, onClose }: {
  session: DeviceSession;
  current: CustomerWifi | null;
  onSaved: (wifi: CustomerWifi) => void;
  onClose: () => void;
}) {
  const [networks, setNetworks] = useState<string[] | null>(null);
  const [ssid, setSsid] = useState(current?.ssid ?? "");
  const [password, setPassword] = useState(current?.password ?? "");
  const [security, setSecurity] = useState(current?.security ?? "WPA");
  const [preview, setPreview] = useState("");
  const [error, setError] = useState("");
  const [busy, setBusy] = useState(false);
  const visible = Boolean(current?.visible);

  useEffect(() => {
    let stop = false;
    void fetch("/api/pos/wifi/networks", { credentials: "same-origin", headers: deviceHeaders(session) })
      .then(async (response) => {
        const body = response.ok ? await response.json() as { networks?: string[] } : {};
        if (!stop) setNetworks(body.networks ?? []);
      })
      .catch(() => { if (!stop) setNetworks([]); });
    return () => { stop = true; };
  }, [session]);

  useEffect(() => {
    let stop = false;
    if (!ssid.trim()) {
      setPreview("");
      return undefined;
    }
    void QRCode.toDataURL(wifiQrText(ssid.trim(), password, security), { margin: 1, width: 200 })
      .then((image) => { if (!stop) setPreview(image); })
      .catch(() => undefined);
    return () => { stop = true; };
  }, [ssid, password, security]);

  async function save(show: boolean) {
    if (!show && !current?.ssid) {
      onClose();
      return;
    }
    setBusy(true);
    setError("");
    const next = show
      ? { ssid: ssid.trim(), password, security, visible: true }
      : { ssid: current?.ssid ?? "", password: current?.password ?? "", security: current?.security ?? "WPA", visible: false };
    try {
      const response = await fetch("/api/pos/wifi", {
        method: "PUT",
        credentials: "same-origin",
        headers: { ...deviceHeaders(session), "Content-Type": "application/json" },
        body: JSON.stringify(next),
      });
      if (!response.ok) {
        const body = await response.json().catch(() => ({})) as { message?: string };
        setError(body.message || "تعذر حفظ الشبكة.");
        return;
      }
      onSaved({ ...next, ssid: next.ssid.trim(), canManage: true });
    } catch {
      setError("تعذر حفظ الشبكة.");
    } finally {
      setBusy(false);
    }
  }

  return (
    <div className="purchase-dialog-backdrop" role="presentation">
      <div className="purchase-dialog customer-wifi-dialog" role="dialog" aria-modal="true" aria-labelledby="customer-wifi-title">
        <h3 id="customer-wifi-title">الإنترنت للزبائن</h3>
        <p className="purchase-hint">{visible ? `الرمز ظاهر الآن على شاشة الزبون (${current?.ssid}).` : "الرمز مخفي عن شاشة الزبون."}</p>
        <div className="customer-wifi-body">
          <div className="customer-wifi-fields">
            <label className="purchase-field"><span>اسم الشبكة</span>
              <input list="customer-wifi-networks" value={ssid} maxLength={32} dir="ltr" placeholder={networks === null ? "جاري البحث عن الشبكات…" : "اختر أو اكتب اسم الشبكة"} onChange={(event) => setSsid(event.target.value)} />
              <datalist id="customer-wifi-networks">
                {(networks ?? []).map((name) => <option key={name} value={name} />)}
              </datalist>
            </label>
            {networks && networks.length > 0 ? (
              <div className="customer-wifi-networks" role="list" aria-label="الشبكات القريبة">
                {networks.map((name) => (
                  <button key={name} type="button" role="listitem" className={name === ssid ? "is-active" : undefined} onClick={() => setSsid(name)}>{name}</button>
                ))}
              </div>
            ) : null}
            {networks && networks.length === 0 ? <p className="purchase-hint">لم تُقرأ الشبكات من هذا الجهاز. اكتب اسم الشبكة.</p> : null}
            <label className="purchase-field"><span>الحماية</span>
              <select value={security} onChange={(event) => setSecurity(event.target.value)}>
                <option value="WPA">WPA/WPA2 (الأشيع)</option>
                <option value="WEP">WEP</option>
                <option value="nopass">بلا كلمة مرور</option>
              </select>
            </label>
            {security === "nopass" ? null : (
              <label className="purchase-field"><span>كلمة المرور</span>
                <input value={password} dir="ltr" autoComplete="off" onChange={(event) => setPassword(event.target.value)} />
              </label>
            )}
          </div>
          <div className="customer-wifi-preview">
            {preview ? <img src={preview} alt="معاينة رمز الشبكة" width={200} height={200} /> : <span>المعاينة تظهر بعد كتابة اسم الشبكة</span>}
          </div>
        </div>
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <div className="purchase-dialog-actions">
          <button type="button" className="primary-button" disabled={busy || !ssid.trim()} onClick={() => void save(true)}>إظهار</button>
          <button type="button" disabled={busy || !visible} onClick={() => void save(false)}>إخفاء</button>
          <button type="button" onClick={onClose}>إغلاق</button>
        </div>
      </div>
    </div>
  );
}
