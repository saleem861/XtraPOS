import { useState } from "react";
import { cameraAvailable } from "../scan/codeScanner";
import { androidScanTarget, androidStaffPath } from "../membership/androidApp";
import { MembershipPhoneShell } from "./MembershipPhoneShell";
import { CodeScannerOverlay } from "./ScanButton";
import "./membershipCard.css";

/**
 * بداية تطبيق VELLPOS على هاتف جديد: الزبون يمسح رمز شاشة المحل فتظهر بطاقته.
 * «دخول الموظفين» (زر صغير أسفل الشاشة، قرار المالك 22 ديسمبر 2026): مسح رمز «إضافة موبايل جديد» مرة واحدة،
 * فيُربط الهاتف بالشركة والفرع، ثم يدخل كل موظف برقمه وكلمة سره.
 */
export function AndroidStartPage({ staff = false, navigate = (url: string) => window.location.assign(url) }: { staff?: boolean; navigate?: (url: string) => void }) {
  const [scanning, setScanning] = useState(false);
  const [error, setError] = useState("");

  function scanned(text: string) {
    setScanning(false);
    const target = androidScanTarget(text);
    if (target && (!staff || target.startsWith("/?link="))) navigate(target);
    else setError(staff
      ? "هذا ليس رمز ربط موبايل. اطلب من المدير فتح «إضافة موبايل جديد» في شاشة الترخيص."
      : "هذا ليس رمز VELLPOS. امسح رمز العضوية الظاهر على شاشة المحل.");
  }

  function scan() {
    setError("");
    if (cameraAvailable()) setScanning(true);
    else setError("لا يمكن فتح الكاميرا من هنا. امسح الرمز بكاميرا الهاتف نفسها.");
  }

  return (
    <MembershipPhoneShell tone="welcome" title={staff ? "دخول الموظفين" : "بطاقة عضويتك"}>
      <p className="mp-text">{staff
        ? "امسح الرمز من شاشة «إضافة موبايل جديد» عند المدير. مرة واحدة فقط، وبعدها تدخل برقمك وكلمة السر."
        : "امسح رمز العضوية الظاهر على شاشة المحل، فتظهر بطاقتك هنا في كل زيارة."}</p>
      {error ? <p className="mcp-error" role="alert">{error}</p> : null}
      <div className="mp-actions">
        <button type="button" className="mp-button" onClick={scan}>مسح الرمز</button>
        {staff ? (
          <button type="button" className="mcp-back" onClick={() => navigate("/?apk=1")}>رجوع إلى بطاقة العضوية</button>
        ) : (
          <>
            <button type="button" className="mcp-back" onClick={() => navigate("/membership/card")}>عندي بطاقة من قبل</button>
            <button type="button" className="mcp-switch mcp-staff" onClick={() => navigate(androidStaffPath)}>دخول الموظفين</button>
          </>
        )}
      </div>
      {scanning ? <CodeScannerOverlay onClose={() => setScanning(false)} onScan={scanned} /> : null}
    </MembershipPhoneShell>
  );
}
