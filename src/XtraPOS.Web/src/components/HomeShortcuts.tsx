import { useCallback, useEffect, useRef, useState, type ComponentType, type PointerEvent as ReactPointerEvent } from "react";
import { ChevronUp, LayoutGrid, PencilLine } from "lucide-react";
import { ScreenHeader } from "./ScreenHeader";

/**
 * «اختصارات» الشاشة الرئيسية (طلب المالك 18 ديسمبر 2026):
 * من «الإعدادات ← تنظيم الواجهة» يختار المستخدم أي بطاقة (خارجية أو داخلية) يريدها اختصاراً،
 * فيظهر في الرئيسية زر «اختصارات» ثابت بالأسفل يفتح لوحة البطاقات بحركة سحب، وتختفي بالنقر ثانية أو بالسحب للأسفل.
 */
export interface HomeShortcut {
  id: string;
  title: string;
  description?: string;
  /** المجموعة: «الشاشة الرئيسية» للبطاقات الخارجية، واسم البطاقة الأم للداخلية. */
  group: string;
  icon: ComponentType;
  open: () => void;
}

const STORAGE_PREFIX = "xtrapos.homeShortcuts.v1.";

export function readHomeShortcuts(userId: string): string[] {
  try {
    const raw = window.localStorage.getItem(STORAGE_PREFIX + userId);
    const parsed: unknown = raw ? JSON.parse(raw) : [];
    return Array.isArray(parsed) ? parsed.filter((value): value is string => typeof value === "string") : [];
  } catch {
    return [];
  }
}

export function writeHomeShortcuts(userId: string, ids: string[]) {
  try {
    window.localStorage.setItem(STORAGE_PREFIX + userId, JSON.stringify(ids));
  } catch {
    // التخزين غير متاح: يبقى الاختيار لهذه الجلسة فقط.
  }
}

/** الاختيار المحفوظ للمستخدم على هذا الجهاز. */
export function useHomeShortcutIds(userId: string) {
  const [ids, setIds] = useState<string[]>(() => readHomeShortcuts(userId));
  useEffect(() => {
    setIds(readHomeShortcuts(userId));
  }, [userId]);
  const update = useCallback((next: string[]) => {
    setIds(next);
    writeHomeShortcuts(userId, next);
  }, [userId]);
  return [ids, update] as const;
}

interface SettingsProps {
  shortcuts: HomeShortcut[];
  selected: string[];
  context?: string;
  onChange: (ids: string[]) => void;
  onBack: () => void;
}

/** «تنظيم الواجهة»: كل البطاقات التي تظهر لهذا المستخدم، مجمّعة، مع مفتاح تفعيل لكل منها. */
export function HomeShortcutsSettingsScreen({ shortcuts, selected, context, onChange, onBack }: SettingsProps) {
  const groups: { name: string; items: HomeShortcut[] }[] = [];
  for (const shortcut of shortcuts) {
    let group = groups.find((entry) => entry.name === shortcut.group);
    if (!group) {
      group = { name: shortcut.group, items: [] };
      groups.push(group);
    }
    group.items.push(shortcut);
  }
  const available = new Set(shortcuts.map((shortcut) => shortcut.id));
  const count = selected.filter((id) => available.has(id)).length;

  function toggle(id: string) {
    // يُحفظ ترتيب البطاقات كما في القائمة، لا ترتيب النقر.
    const next = selected.includes(id) ? selected.filter((value) => value !== id) : [...selected, id];
    const order = new Map(shortcuts.map((shortcut, index) => [shortcut.id, index]));
    next.sort((a, b) => (order.get(a) ?? 9999) - (order.get(b) ?? 9999));
    onChange(next);
  }

  return (
    <section className="card settings-screen shortcuts-settings">
      <ScreenHeader title="تنظيم الواجهة" context={context} onBack={onBack} />
      <p className="shortcuts-settings-intro">
        اختر البطاقات التي تريدها اختصاراً سريعاً. تظهر في الشاشة الرئيسية داخل «اختصارات» بالأسفل.
        <strong>{count ? ` المختار: ${count}` : " لم تختر أي بطاقة بعد."}</strong>
      </p>
      {groups.map((group) => (
        <fieldset key={group.name} className="shortcuts-group">
          <legend>{group.name}</legend>
          {group.items.map((shortcut) => {
            const Icon = shortcut.icon;
            const on = selected.includes(shortcut.id);
            return (
              <label key={shortcut.id} className={`shortcuts-option${on ? " is-on" : ""}`}>
                <span className="shortcuts-option-icon" aria-hidden="true"><Icon /></span>
                <span className="shortcuts-option-copy">
                  <strong>{shortcut.title}</strong>
                  {shortcut.description ? <small>{shortcut.description}</small> : null}
                </span>
                <span className="shortcuts-switch">
                  <input type="checkbox" checked={on} onChange={() => toggle(shortcut.id)} aria-label={shortcut.title} />
                  <span className="shortcuts-switch-track" aria-hidden="true" />
                </span>
              </label>
            );
          })}
        </fieldset>
      ))}
      {count ? (
        <button className="ghost-button shortcuts-clear" type="button" onClick={() => onChange([])}>إلغاء كل الاختصارات</button>
      ) : null}
    </section>
  );
}

interface DockProps {
  shortcuts: HomeShortcut[];
  /** زر «تعديل» في رأس اللوحة: يفتح «تنظيم الواجهة» لإضافة اختصار أو إزالته. */
  onEdit?: () => void;
}

const DRAG_THRESHOLD = 48;
const TAP_SLOP = 6;

/** زر «اختصارات» العائم ولوحة البطاقات التي تنسحب من الأسفل. */
export function HomeShortcutsDock({ shortcuts, onEdit }: DockProps) {
  const [open, setOpen] = useState(false);
  const [drag, setDrag] = useState<number | null>(null);
  const sheetRef = useRef<HTMLDivElement | null>(null);
  const start = useRef<{ y: number; id: number } | null>(null);
  const dragged = useRef(false);

  useEffect(() => {
    if (!open) return;
    const onKey = (event: KeyboardEvent) => {
      if (event.key === "Escape") setOpen(false);
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [open]);

  if (!shortcuts.length) return null;

  // المسافة التي تُخفي اللوحة كاملة تحت الحافة السفلية.
  const hidden = (sheetRef.current?.offsetHeight ?? 480) + 120;
  const base = open ? 0 : hidden;
  const offset = drag === null ? null : Math.min(hidden, Math.max(0, base + drag));
  const progress = offset === null ? (open ? 1 : 0) : 1 - offset / hidden;

  function onPointerDown(event: ReactPointerEvent<HTMLElement>) {
    if (event.pointerType === "mouse" && event.button !== 0) return;
    start.current = { y: event.clientY, id: event.pointerId };
    dragged.current = false;
    event.currentTarget.setPointerCapture?.(event.pointerId);
  }

  function onPointerMove(event: ReactPointerEvent<HTMLElement>) {
    if (!start.current || start.current.id !== event.pointerId) return;
    const dy = event.clientY - start.current.y;
    if (drag !== null || Math.abs(dy) > TAP_SLOP) setDrag(dy);
  }

  // النقر يُعالَج في onClick؛ هنا السحب فقط، ويُلغى النقر الذي يلي السحب.
  function finish(event: ReactPointerEvent<HTMLElement>) {
    if (!start.current || start.current.id !== event.pointerId) return;
    const dy = event.clientY - start.current.y;
    start.current = null;
    setDrag(null);
    if (Math.abs(dy) <= TAP_SLOP) return;
    dragged.current = true;
    if (dy < -DRAG_THRESHOLD) {
      setOpen(true);
    } else if (dy > DRAG_THRESHOLD) {
      setOpen(false);
    }
  }

  function tapped(action: () => void) {
    if (dragged.current) {
      dragged.current = false;
      return;
    }
    action();
  }

  function cancel() {
    start.current = null;
    setDrag(null);
  }

  const sheetStyle = offset === null ? undefined : { transform: `translate(var(--shortcuts-x, 0), ${offset}px)`, transition: "none" };

  return (
    <div className={`shortcuts-dock${open ? " is-open" : ""}${drag !== null ? " is-dragging" : ""}`}>
      <div
        className="shortcuts-backdrop"
        style={{ opacity: progress, pointerEvents: open ? "auto" : "none" }}
        onClick={() => setOpen(false)}
        aria-hidden="true"
      />
      <div
        ref={sheetRef}
        className="shortcuts-sheet"
        style={sheetStyle}
        role="dialog"
        aria-label="اختصارات"
        aria-hidden={!open}
        inert={!open ? true : undefined}
      >
        <div
          className="shortcuts-sheet-head"
          onPointerDown={onPointerDown}
          onPointerMove={onPointerMove}
          onPointerUp={finish}
          onPointerCancel={cancel}
          onClick={() => tapped(() => setOpen(false))}
        >
          <span className="shortcuts-grip" aria-hidden="true" />
          <strong>اختصارات</strong>
          {onEdit ? (
            <button
              type="button"
              className="shortcuts-edit"
              title="تعديل الاختصارات"
              onPointerDown={(event) => event.stopPropagation()}
              onClick={(event) => {
                event.stopPropagation();
                setOpen(false);
                onEdit();
              }}
            >
              <PencilLine aria-hidden="true" />
              <span>تعديل</span>
            </button>
          ) : null}
        </div>
        <div className="shortcuts-grid">
          {shortcuts.map((shortcut) => {
            const Icon = shortcut.icon;
            return (
              <button
                key={shortcut.id}
                type="button"
                className="shortcuts-card"
                data-screen={shortcut.id}
                onClick={() => {
                  setOpen(false);
                  shortcut.open();
                }}
              >
                <span className="shortcuts-card-icon" aria-hidden="true"><Icon /></span>
                <span className="shortcuts-card-copy">
                  <strong>{shortcut.title}</strong>
                  {shortcut.group !== HOME_GROUP ? <small>{shortcut.group}</small> : null}
                </span>
              </button>
            );
          })}
        </div>
      </div>
      <button
        type="button"
        className="shortcuts-bar"
        aria-expanded={open}
        onPointerDown={onPointerDown}
        onPointerMove={onPointerMove}
        onPointerUp={finish}
        onPointerCancel={cancel}
        onClick={() => tapped(() => setOpen((value) => !value))}
      >
        <span className="shortcuts-bar-grip" aria-hidden="true" />
        <span className="shortcuts-bar-label">
          <LayoutGrid aria-hidden="true" />
          <strong>اختصارات</strong>
          <span className="shortcuts-bar-count">{shortcuts.length}</span>
        </span>
        <ChevronUp className="shortcuts-bar-chevron" aria-hidden="true" />
      </button>
    </div>
  );
}

export const HOME_GROUP = "الشاشة الرئيسية";
