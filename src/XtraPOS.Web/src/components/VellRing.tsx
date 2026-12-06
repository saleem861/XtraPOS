// علامة Vell المتحركة لمؤشرات الانتظار: حلقة تدور حول شعار التطبيق وأعمدته تنبض.
export function VellRing() {
  return (
    <svg className="xp-wait-ring" viewBox="0 0 72 72" aria-hidden="true" focusable="false">
      <circle className="xp-wait-track" cx="36" cy="36" r="33" fill="none" strokeWidth="4" />
      <g className="xp-wait-orbit">
        <path d="M36 3a33 33 0 0 1 33 33" fill="none" stroke="#0e7c73" strokeWidth="4" strokeLinecap="round" />
      </g>
      <rect x="16" y="16" width="40" height="40" rx="9" fill="#143049" />
      <rect x="22" y="22" width="28" height="28" rx="4" fill="#fff" />
      <rect className="xp-wait-bar" x="26" y="34" width="4.5" height="12" rx="1.5" fill="#0e7c73" />
      <rect className="xp-wait-bar xp-wait-bar-2" x="33.7" y="28" width="4.5" height="18" rx="1.5" fill="#0e7c73" />
      <rect className="xp-wait-bar xp-wait-bar-3" x="41.5" y="31" width="4.5" height="15" rx="1.5" fill="#0e7c73" />
    </svg>
  );
}
