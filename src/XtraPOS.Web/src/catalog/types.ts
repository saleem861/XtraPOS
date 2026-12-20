export type ItemActivity = "active" | "inactive" | "all";

export type ItemSort = "number" | "name";

export interface ItemQuery {
  search: string;
  activity: ItemActivity;
  page: number;
  pageSize: number;
  sort: ItemSort;
  resolvePrice?: boolean;
  customerId?: string | null;
  exact?: boolean;
}

export interface ItemListItem {
  itemId: string;
  itemNumber: string;
  itemName: string;
  itemType?: string | null;
  manufacturer?: string | null;
  classification?: string | null;
  isActive: boolean;
  isProhibited: boolean;
  resolvedPrice?: number | null;
}

export interface ItemPage {
  items: ItemListItem[];
  totalCount: number;
  page: number;
  pageSize: number;
}

export interface ItemDetail {
  itemId: string;
  itemNumber: string;
  itemName: string;
  itemType?: string | null;
  manufacturer?: string | null;
  color?: string | null;
  taste?: string | null;
  size?: string | null;
  packing?: string | null;
  classification?: string | null;
  countryOfOrigin?: string | null;
  productType?: string | null;
  isActive: boolean;
  isProhibited: boolean;
  isPublishedOnline: boolean;
  parentItemNumber?: string | null;
  parentItemName?: string | null;
}

export interface ItemPrice {
  priceCode: string;
  priceName: string;
  price?: number | null;
  defaultPrice?: number | null;
  branchPrice?: number | null;
}

export interface ItemUnit {
  unitsPerPackage: number;
  internalUnitItemNumber?: string | null;
  recordedUnitName?: string | null;
  currentItemName?: string | null;
}

export interface ItemUnits {
  units: ItemUnit[];
  ownsPhysicalStock: boolean;
  stockOwnerItemNumber: string;
  stockOwnerItemName: string;
  baseQuantityFactor: number;
}

/** الخادم يعيد «Known» دوماً؛ القيمتان الأخريان باقيتان للتوافق مع نسخ أقدم. */
export type QuantityState = "BranchPending" | "NotCounted" | "Known";

export interface ItemInventory {
  branchReady: boolean;
  isDerived: boolean;
  stockOwnerItemNumber?: string | null;
  stockOwnerItemName?: string | null;
  baseQuantityFactor: number;
  quantityState: QuantityState;
  onHandQuantity?: number | null;
}

export interface ItemMovement {
  occurredAt: string;
  movementName: string;
  quantityDelta: number;
  notes?: string | null;
  referenceType?: string | null;
}

export interface ItemStockBranch {
  branchId: string;
  branchName: string;
  isCurrent: boolean;
}

export interface ItemWriteResult {
  rowVersion: string;
  changeVersion?: number | null;
}

export interface ItemEditPrice {
  priceCode: string;
  priceName: string;
  defaultPrice?: number | null;
  branchPrice?: number | null;
  defaultRowVersion?: string | null;
}

export interface ItemEditForm {
  topology: "Standalone" | "CentralLinked" | "Central";
  centralReachable: boolean;
  masterReadOnly: boolean;
  masterReadOnlyMessage?: string | null;
  canEditMaster: boolean;
  canEditBranchState: boolean;
  canEditBranchPrice: boolean;
  itemName: string;
  itemType?: string | null;
  manufacturer?: string | null;
  color?: string | null;
  taste?: string | null;
  size?: string | null;
  packing?: string | null;
  classification?: string | null;
  countryOfOrigin?: string | null;
  productType?: string | null;
  parentItemId?: string | null;
  isActive: boolean;
  isProhibited: boolean;
  isPublishedOnline: boolean;
  rowVersion?: string | null;
  unitCost?: number | null;
  isAvailable: boolean;
  branchActive: boolean;
  prices: ItemEditPrice[];
}

export interface ItemMasterInput {
  itemNumber?: string | null;
  itemName: string;
  itemType?: string | null;
  manufacturer?: string | null;
  color?: string | null;
  taste?: string | null;
  size?: string | null;
  packing?: string | null;
  classification?: string | null;
  countryOfOrigin?: string | null;
  productType?: string | null;
  parentItemId?: string | null;
  isActive: boolean;
  isProhibited: boolean;
  isPublishedOnline: boolean;
  rowVersion?: string | null;
}

/** «أرقام الطلب» لصنف في فرع (بوحدة الصنف المعروض: العبوة ÷ عدد حباتها). */
export interface ItemReorderBranch {
  branchId: string;
  branchName: string | null;
  onHand: number | null;
  dailyDemand: number;
  inStockDays: number;
  windowDays: number;
  soldQuantity: number;
  maxDailySold: number;
  cappedDays: number;
  safetyStock: number;
  reorderPoint: number;
  leadTimeDays: number;
  belowReorderPoint: boolean;
}

export interface ItemReorderFigures {
  itemId: string;
  itemNumber: string;
  itemName: string | null;
  ownerItemId: string;
  ownerItemNumber: string;
  ownerItemName: string | null;
  isPackage: boolean;
  unitsPerPackage: number;
  windowDays: number;
  computedAt: string | null;
  leadTime: {
    days: number;
    autoDays: number | null;
    manualDays: number | null;
    source: string;
    sourceLabel: string;
    autoSourceLabel: string;
    supplierName: string | null;
    deliveries: number;
    updatedByName: string | null;
    updatedAt: string | null;
  };
  branches: ItemReorderBranch[];
  total: { dailyDemand: number; safetyStock: number; reorderPoint: number; onHand: number; onOrder: number; belowReorderPoint: boolean };
}

export interface ItemReorderView {
  canEditLeadTime: boolean;
  figures: ItemReorderFigures;
}

export interface ItemCatalogClient {
  loadItems(query: ItemQuery): Promise<ItemPage>;
  loadDetail(itemId: string): Promise<ItemDetail>;
  loadPrices(itemId: string): Promise<ItemPrice[]>;
  loadUnits(itemId: string): Promise<ItemUnits>;
  /** branchId: فرع آخر (من المركز)؛ بلا قيمة = فرع هذا الجهاز. */
  loadInventory(itemId: string, branchId?: string): Promise<ItemInventory>;
  loadMovements(itemId: string, branchId?: string): Promise<ItemMovement[]>;
  loadStockBranches?(): Promise<ItemStockBranch[]>;
  /** «أرقام الطلب» من المركز. */
  loadReorder?(itemId: string): Promise<ItemReorderView>;
  /** مدة التوريد اليدوية بالأيام، أو null للرجوع للحساب التلقائي. */
  saveLeadTime?(itemId: string, days: number | null): Promise<ItemReorderView>;
  /** «حذف» = إيقاف الصنف (لا حذف نهائي)، والموقوف يُعاد. */
  setActive?(itemId: string, isActive: boolean): Promise<void>;
  loadEditForm(itemId: string): Promise<ItemEditForm>;
  saveMaster(itemId: string, body: ItemMasterInput): Promise<ItemWriteResult>;
  saveUnits(itemId: string, body: { rowVersion?: string | null; units: Array<{ itemUnitId?: string | null; unitsPerPackage: number; internalUnitItemId?: string | null; internalUnitItemNumber?: string | null; internalUnitItemName?: string | null; isActive: boolean }> }): Promise<ItemWriteResult>;
  saveDefaultPrice(itemId: string, body: { priceCode: string; price: number; rowVersion?: string | null }): Promise<ItemWriteResult>;
  saveBranchPrice(itemId: string, body: { priceCode: string; price?: number | null }): Promise<void>;
  saveBranchState(itemId: string, body: { unitCost?: number | null; isAvailable: boolean; isActive: boolean }): Promise<void>;
  loadImage?(itemId: string, size: "thumb" | "full"): Promise<Blob>;
  saveImage?(itemId: string, body: { contentType: string; fullImage: string; thumbImage: string; fullWidth: number; fullHeight: number }): Promise<void>;
  deleteImage?(itemId: string): Promise<void>;
  /** «تصحيح الكمية» من نافذة المخزون (Inventory.CorrectQuantity). branchId: الفرع المختار؛ بلا قيمة = فرع الجهاز. */
  correctQuantity?(itemId: string, body: { correctionId: string; quantity: number; reason: string; branchId?: string }): Promise<void>;
}
