import type { InputHTMLAttributes } from "react";
import { displayIsoDate } from "../dateFormat";

/**
 * خانة تاريخ تعرض dd/mm/yyyy دائماً (المالك 4 ديسمبر). خانة المتصفح type=date تتبع لغة الجهاز
 * (11/28/2026 على موبايل إنجليزي) ولا تُفرض صيغتها، فتبقى هي الخانة الفعلية (نفس القيمة yyyy-mm-dd
 * والمنتقي الأصلي) لكن شفافة، والنص المعروض فوقها من CSS (لا يدخل في اسم الخانة).
 */
export function DateInput({ value, className, ...rest }: Omit<InputHTMLAttributes<HTMLInputElement>, "type" | "value"> & { value: string }) {
  return (
    <span className={className ? `date-input ${className}` : "date-input"} data-display={displayIsoDate(value) || "dd/mm/yyyy"} data-empty={value ? undefined : "true"}>
      <input
        {...rest}
        type="date"
        value={value}
        onClick={(event) => {
          // على الكمبيوتر: النقر في أي مكان من الخانة يفتح المنتقي.
          try { (event.currentTarget as HTMLInputElement & { showPicker?: () => void }).showPicker?.(); } catch { /* غير مدعوم */ }
          rest.onClick?.(event);
        }}
      />
    </span>
  );
}
