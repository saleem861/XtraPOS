import { Barcode, CircleDollarSign, Gift, ListChecks, PackagePlus, PackageSearch, Zap } from "lucide-react";
import { ScreenHeader } from "./ScreenHeader";

/** قائمة «الأصناف» في الرئيسية: استعراض الأصناف، طباعة الباركود، تكلفة صنف، إضافة صنف، الأصناف السريعة، العروض والحزم. كل بطاقة لمن يملك صلاحيتها. */
export function ItemsMenuScreen({ onBack, onBrowse, onLabels, onItemCost, onAddItem, onQuickItems, onOffers, onLists }: {
  onBack: () => void;
  onBrowse: () => void;
  onLabels?: () => void;
  onItemCost?: () => void;
  onAddItem?: () => void;
  onQuickItems?: () => void;
  onOffers?: () => void;
  onLists?: () => void;
}) {
  return (
    <section className="card home-menu" dir="rtl" aria-label="الأصناف">
      <ScreenHeader title="الأصناف" onBack={onBack} />
      <div className="home-nav">
        <button className="home-nav-card" type="button" data-screen="items.browse" onClick={onBrowse}>
          <span className="home-nav-icon" aria-hidden="true"><PackageSearch /></span>
          <span><strong>استعراض الأصناف</strong><small>بحث وتفاصيل الصنف وأسعاره ومخزونه</small></span>
        </button>
        {onLabels ? (
          <button className="home-nav-card" type="button" data-screen="items.labels" onClick={onLabels}>
            <span className="home-nav-icon" aria-hidden="true"><Barcode /></span>
            <span><strong>طباعة الباركود</strong><small>ملصقات بالاسم والرقم والسعر، بعدد ما ورد</small></span>
          </button>
        ) : null}
        {onItemCost ? (
          <button className="home-nav-card" type="button" data-screen="items.cost" onClick={onItemCost}>
            <span className="home-nav-icon" aria-hidden="true"><CircleDollarSign /></span>
            <span><strong>تكلفة صنف</strong><small>بكم ورد الصنف ومن أي تاجر، الأحدث أولاً</small></span>
          </button>
        ) : null}
        {onAddItem ? (
          <button className="home-nav-card" type="button" data-screen="items.add" onClick={onAddItem}>
            <span className="home-nav-icon" aria-hidden="true"><PackagePlus /></span>
            <span><strong>إضافة صنف</strong><small>تعريف صنف جديد بأسعاره وتصنيفه</small></span>
          </button>
        ) : null}
        {onQuickItems ? (
          <button className="home-nav-card" type="button" data-screen="items.quick" onClick={onQuickItems}>
            <span className="home-nav-icon" aria-hidden="true"><Zap /></span>
            <span><strong>الأصناف السريعة</strong><small>أزرار الأصناف في شاشة البيع</small></span>
          </button>
        ) : null}
        {onOffers ? (
          <button className="home-nav-card" type="button" data-screen="items.offers" onClick={onOffers}>
            <span className="home-nav-icon" aria-hidden="true"><Gift /></span>
            <span><strong>العروض والحزم</strong><small>حزمة أصناف أو كمية بسعر خاص، وأداء كل عرض</small></span>
          </button>
        ) : null}
        {onLists ? (
          <button className="home-nav-card" type="button" onClick={onLists}>
            <span className="home-nav-icon" aria-hidden="true"><ListChecks /></span>
            <span><strong>قوائم الأصناف</strong><small>الأنواع والمصانع والألوان والأحجام والتصنيفات</small></span>
          </button>
        ) : null}
      </div>
    </section>
  );
}
