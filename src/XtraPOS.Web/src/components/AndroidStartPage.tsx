import { useState } from "react";
import { cameraAvailable } from "../scan/codeScanner";
import { cloudStartUrl } from "../api/cloud";
import { staffEntryUrl } from "../api/staffEntry";
import { androidLinkTarget } from "../membership/androidApp";
import { MembershipPhoneShell } from "./MembershipPhoneShell";
import { CodeScannerOverlay } from "./ScanButton";
import "./membershipCard.css";

/**
 * بداية تطبيق VELLPOS على هاتف غير مربوط: مسح رمز «إضافة موبايل جديد» مرة واحدة، فيُربط الهاتف بالشركة والفرع،
 * ثم يدخل كل موظف برقمه وكلمة سره. أو بلا رمز: يرسل رسالة واتساب من رقمه المسجل (المالك 26 ديسمبر 2026).
 */
export function AndroidStartPage({ navigate = (url: string) => window.location.assign(url), onBack }: { navigate?: (url: string) => void; onBack?: () => void }) {
  const [scanning, setScanning] = useState(false);
  const [error, setError] = useState("");

  function scanned(text: string) {
    setScanning(false);
    const target = androidLinkTarget(text);
    if (target) navigate(target);
    else setError("هذا ليس رمز ربط موبايل. اطلب من المدير فتح «إضافة موبايل جديد» في شاشة الترخيص.");
  }

  function scan() {
    setError("");
    if (cameraAvailable()) setScanning(true);
    else setError("لا يمكن فتح الكاميرا من هنا. امسح الرمز بكاميرا الهاتف نفسها.");
  }

  return (
    <MembershipPhoneShell tone="welcome" title="دخول الموظفين" foot="VellPOS">
      <p className="mp-text">امسح الرمز من شاشة «إضافة موبايل جديد» عند المدير. أو أرسل رسالة واتساب من رقمك المسجل في نظام الشركة.</p>
      {error ? <p className="mcp-error" role="alert">{error}</p> : null}
      <div className="mp-actions">
        <button type="button" className="mp-button" onClick={scan}>مسح الرمز</button>
        <button type="button" className="mp-button is-outline" onClick={() => navigate(staffEntryUrl)}>الدخول برسالة واتساب</button>
        <button type="button" className="mp-button is-outline" onClick={() => navigate(cloudStartUrl)}>صاحب محل: افتح محلك</button>
        {onBack ? <button type="button" className="mp-button is-quiet" onClick={onBack}>رجوع</button> : null}
      </div>
      {scanning ? <CodeScannerOverlay onClose={() => setScanning(false)} onScan={scanned} /> : null}
    </MembershipPhoneShell>
  );
}
