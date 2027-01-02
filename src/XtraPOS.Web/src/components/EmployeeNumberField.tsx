import { useEffect, useState, type KeyboardEvent } from "react";
import { fetchLoginEmployees } from "../api/client";
import { exactEmployee, suggestEmployees, type LoginEmployee } from "../login/employeeSuggestions";
import type { DeviceSession } from "../types/setup";

/**
 * حقل رقم الموظف في شاشتي الدخول (جهاز الفرع والجهاز التابع): يقترح الموظفين أثناء الكتابة فقط.
 * لا يكمل النص وحده؛ يُختار الاقتراح بالضغط عليه أو بالأسهم ثم Enter.
 */
export function EmployeeNumberField({ id, label, session, value, onChange, onPicked, disabled, inputMode }: {
  id: string;
  label: string;
  session: DeviceSession;
  value: string;
  onChange: (value: string) => void;
  onPicked: () => void;
  disabled: boolean;
  /** none: لوحة الأحرف ظاهرة في الشاشة نفسها. numeric: لوحة أرقام الهاتف. */
  inputMode?: "none" | "numeric" | "text";
}) {
  const [employees, setEmployees] = useState<LoginEmployee[]>([]);
  const [listOpen, setListOpen] = useState(false);
  const [highlight, setHighlight] = useState(-1);
  const suggestions = listOpen ? suggestEmployees(employees, value) : [];
  const matched = exactEmployee(employees, value);

  // قائمة أرقام الموظفين كقائمة النظام القديم: تُجلب مرة عند فتح الشاشة.
  useEffect(() => {
    let alive = true;
    void fetchLoginEmployees(session).then((list) => {
      if (alive) setEmployees(list);
    });
    return () => {
      alive = false;
    };
  }, [session]);

  function pickEmployee(employee: LoginEmployee) {
    onChange(employee.number);
    setListOpen(false);
    setHighlight(-1);
    onPicked();
  }

  function handleKey(event: KeyboardEvent<HTMLInputElement>) {
    if (event.key === "ArrowDown" || event.key === "ArrowUp") {
      event.preventDefault();
      const list = suggestEmployees(employees, value);
      if (list.length === 0) return;
      setListOpen(true);
      setHighlight((current) => {
        if (event.key === "ArrowDown") return current + 1 >= list.length ? 0 : current + 1;
        return current <= 0 ? list.length - 1 : current - 1;
      });
      return;
    }
    if (event.key === "Escape") {
      setListOpen(false);
      setHighlight(-1);
      return;
    }
    if (event.key === "Enter" && listOpen && highlight >= 0 && suggestions[highlight]) {
      event.preventDefault();
      pickEmployee(suggestions[highlight]);
    }
  }

  return (
    <label className="field login-employee-field" htmlFor={id}>
      <span>{label}</span>
      <input
        id={id}
        name="username"
        inputMode={inputMode}
        role="combobox"
        aria-autocomplete="list"
        aria-expanded={suggestions.length > 0}
        aria-controls="login-employee-list"
        aria-activedescendant={highlight >= 0 && suggestions[highlight] ? `login-employee-${highlight}` : undefined}
        autoCapitalize="off"
        autoCorrect="off"
        spellCheck={false}
        value={value}
        onChange={(event) => {
          onChange(event.target.value);
          setListOpen(true);
          setHighlight(-1);
        }}
        onFocus={() => setListOpen(true)}
        onBlur={() => setListOpen(false)}
        onKeyDown={handleKey}
        autoComplete="username"
        disabled={disabled}
      />
      {suggestions.length > 0 ? (
        <ul className="login-employee-list" id="login-employee-list" role="listbox" aria-label="الموظفون">
          {suggestions.map((employee, index) => (
            <li
              key={employee.number}
              id={`login-employee-${index}`}
              role="option"
              aria-selected={index === highlight}
              onMouseDown={(event) => {
                event.preventDefault();
                pickEmployee(employee);
              }}
            >
              <strong>{employee.number}</strong>
              <span>{employee.name}</span>
            </li>
          ))}
        </ul>
      ) : null}
      {matched?.name ? <small className="login-employee-name">{matched.name}</small> : null}
    </label>
  );
}
