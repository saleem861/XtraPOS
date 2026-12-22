import type { ReactNode } from "react";
import { code128Bars, readableOn, spacedCardNumber } from "../membership/walletCard";
import "./membershipCard.css";

/** ما يُكتب على بطاقة العضوية كما يعيده الخادم (MembershipWalletCardFace). */
export interface WalletCardFace {
  number: string;
  spaced?: string;
  name: string;
  title: string;
  subtitle: string;
  address?: string | null;
  background: string;
  tier?: string | null;
}

/** بطاقة دخلها زبون بلا اسم (MembershipWalletCard.GuestName): لا يظهر سطر الاسم. */
const guestName = "عضو";

/** باركود Code 128 (ليس QR) يقرؤه قارئ الباركود عند البائع من شاشة الهاتف. */
export function CardBarcode({ number }: { number: string }) {
  const { bars, width } = code128Bars(number);
  if (bars.length === 0) return null;
  const quiet = 10;
  return (
    <svg className="mc-barcode" viewBox={`0 0 ${width + quiet * 2} 60`} preserveAspectRatio="none" role="img" aria-label={`باركود العضوية ${number}`} shapeRendering="crispEdges">
      <rect x="0" y="0" width={width + quiet * 2} height="60" fill="#fff" />
      {bars.map((bar) => <rect key={bar.x} x={bar.x + quiet} y="0" width={bar.width} height="60" fill="#000" />)}
    </svg>
  );
}

/** شكل البطاقة: على هاتف الزبون بعد إنشائها، وفي معاينة «تصميم بطاقة العضوية» بالإعدادات. */
export function MembershipCardFace({ card, sampleBarcode = false, live }: { card: WalletCardFace; sampleBarcode?: boolean; live?: ReactNode }) {
  const text = readableOn(card.background);
  const number = card.number || (sampleBarcode ? "9944000000000000" : "");
  return (
    <div className="mc-card" style={{ background: `linear-gradient(135deg, ${card.background} 0%, color-mix(in srgb, ${card.background} 78%, #000) 100%)`, color: text }} dir="rtl">
      <div className="mc-head">
        <span className="mc-mark" aria-hidden="true" style={{ color: card.background, background: text }}>{Array.from(card.title.trim())[0] ?? ""}</span>
        <span className="mc-titles">
          <strong className="mc-title">{card.title}</strong>
          <span className="mc-subtitle">{card.subtitle}</span>
        </span>
        {card.tier ? <span className="mc-tier" style={{ borderColor: text }}>{card.tier}</span> : null}
      </div>
      {card.name === guestName ? null : (
        <div className="mc-member">
          <span className="mc-label">العضو</span>
          <strong className="mc-name">{card.name || "اسم الزبون"}</strong>
        </div>
      )}
      {live ? <div className="mc-code">{live}</div> : number ? (
        <div className="mc-code">
          <CardBarcode number={number} />
          <span className="mc-number" dir="ltr">{card.spaced || spacedCardNumber(number)}</span>
        </div>
      ) : null}
      {card.address ? <p className="mc-address">{card.address}</p> : null}
    </div>
  );
}
