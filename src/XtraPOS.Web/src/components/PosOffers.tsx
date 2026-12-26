import { CirclePlus, Gift } from "lucide-react";
import type { AppliedOffer } from "../cart/model";
import { formatPosMoney } from "../cart/decimal";
import { componentLabel, negated, type OfferHint, type SaleOffer } from "../cart/offers";
import "./offers.css";

/** تحت أسطر السلة: العروض المطبقة وخصمها، وتنبيه للبائع بما ينقص ليأخذ الزبون العرض. */
export function OfferRows({ applied, hint, onAdd }: {
  applied: AppliedOffer[];
  hint: OfferHint | null;
  onAdd: (itemNumber: string, quantity: number) => void;
}) {
  if (applied.length === 0 && !hint) return null;
  return (
    <div className="pos-offers">
      {applied.map((offer) => (
        <div key={`${offer.offerId}:${offer.count < 0 ? "return" : "sale"}`} className="pos-offer-row" role="status">
          <Gift aria-hidden="true" />
          <span className="pos-offer-name">{offer.name}{offer.count === 1 ? "" : <b dir="ltr"> ×{offer.count}</b>}</span>
          {offer.discount === "0" ? <strong>بنفس السعر</strong> : <strong dir="ltr">{negated(offer.discount)} ₪</strong>}
        </div>
      ))}
      {hint ? (
        <div className="pos-offer-hint">
          <Gift aria-hidden="true" />
          <span>
            <b>{hint.offer.name} بـ {formatPosMoney(String(hint.offer.price))} ₪</b>
            <small>ينقص: {hint.missing.map(componentLabel).join(" و ")}</small>
          </span>
          {hint.addItem ? (
            <button type="button" onMouseDown={(event) => event.preventDefault()} onClick={() => onAdd(hint.addItem!.itemNumber, hint.addItem!.quantity)}>
              <CirclePlus aria-hidden="true" />أضف
            </button>
          ) : null}
        </div>
      ) : null}
    </div>
  );
}

/** والسلة فارغة: عروض اليوم، ليعرضها البائع على الزبون. */
export function ActiveOffersNote({ offers }: { offers: SaleOffer[] }) {
  if (offers.length === 0) return null;
  return (
    <div className="pos-offers-today" aria-label="عروض اليوم">
      <h4><Gift aria-hidden="true" />عروض اليوم</h4>
      <ul>
        {offers.slice(0, 6).map((offer) => (
          <li key={offer.offerId}>
            <b>{offer.name}</b>
            <span>{offer.components.map(componentLabel).join(" + ")}</span>
            <strong>{formatPosMoney(String(offer.price))} ₪</strong>
          </li>
        ))}
      </ul>
      {offers.length > 6 ? <small>و{offers.length - 6} غيرها</small> : null}
    </div>
  );
}
