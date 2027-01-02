using System.Data;
using System.Reflection;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Catalog;

namespace XtraPOS.Api.Data.Central;

public sealed class CentralMigrationRunner
{
    public const string MigrationId = "001_CentralFoundation";
    public const string MigrationName = "Central foundation";
    public const string OwnershipMigrationId = "002_ItemOwnership";
    public const string OwnershipMigrationName = "Item ownership";
    public const string BranchCodeMigrationId = "003_BranchCodeUniqueness";
    public const string BranchCodeMigrationName = "Branch code uniqueness";
    public const string UserAdministrationMigrationId = "004_UserAdministration";
    public const string UserAdministrationMigrationName = "User administration";
    public const string CustomerMasterMigrationId = "005_CustomerMaster";
    public const string CustomerMasterMigrationName = "Customer master";
    public const string ArabicSearchMigrationId = "006_ArabicSearchKeys";
    public const string ArabicSearchMigrationName = "Arabic search keys";
    public const string CustomerVerificationMigrationId = "007_CustomerVerificationAndSpecialPrices";
    public const string CustomerVerificationMigrationName = "Customer verification and special prices";
    public const string TwilioVerificationMigrationId = "008_TwilioPhoneVerification";
    public const string TwilioVerificationMigrationName = "Twilio phone verification";
    public const string RegistrationVerificationMigrationId = "009_RegistrationPhoneVerification";
    public const string RegistrationVerificationMigrationName = "Registration phone verification";
    public const string QuantitySpecialPriceMigrationId = "010_QuantitySpecialPrices";
    public const string QuantitySpecialPriceMigrationName = "Quantity special prices";
    public const string CustomerCreditMigrationId = "011_CustomerCredit";
    public const string CustomerCreditMigrationName = "Customer credit authority";
    public const string CreditCollectionMigrationId = "012_CreditCollections";
    public const string CreditCollectionMigrationName = "Credit collections";
    public const string ReceivableSaleNumberMigrationId = "013_ReceivableSaleNumber";
    public const string CreditReversalMigrationId = "014_CreditReversals";
    public const string CreditReversalMigrationName = "Credit repayment reversals";
    public const string ReceivableSaleNumberMigrationName = "Receivable sale number";
    public const string CentralPosMigrationId = "015_CentralPosAndBranchSql";
    public const string CentralPosMigrationName = "Central POS registry and branch SQL endpoints";
    public const string CustomerReferenceMigrationId = "016_CustomerReferenceData";
    public const string CustomerReferenceMigrationName = "Customer reference data";
    public const string CustomerReferenceRetryMigrationId = "017_CustomerReferenceDataRetry";
    public const string CustomerReferenceRetryMigrationName = "Customer reference data retry";
    public const string StagingBusinessReferenceMigrationId = "018_StagingSmokerWorldReference";
    public const string StagingBusinessReferenceMigrationName = "Staging Smoker World customer reference";
    public const string SmartMembershipMigrationId = "019_SmartMembership";
    public const string SmartMembershipMigrationName = "Smart membership";
    public const string MembershipAuthMigrationId = "020_MembershipAuthAttempts";
    public const string MembershipAuthMigrationName = "Membership auth attempts";
    public const string CustomerReferenceForBusinessMigrationId = "021_CustomerReferenceForExistingBusiness";
    public const string CustomerReferenceForBusinessMigrationName = "Customer reference for existing businesses";
    public const string MembershipPendingEnrollmentMigrationId = "022_MembershipPendingEnrollment";
    public const string MembershipPendingEnrollmentMigrationName = "Membership pending enrollment";
    public const string MembershipDisplayMigrationId = "023_MembershipDisplayAndException";
    public const string MembershipDisplayMigrationName = "Membership display and exception";
    public const string MembershipCounterMigrationId = "024_MembershipCounterCode";
    public const string MembershipCounterMigrationName = "Stable POS membership counter code";
    public const string MembershipCounterDayMigrationId = "025_MembershipCounterDay";
    public const string MembershipCounterDayMigrationName = "Daily POS membership counter code";
    public const string CreditFinancialEventMigrationId = "026_CreditFinancialEvents";
    public const string CreditFinancialEventMigrationName = "Credit financial events";
    public const string SyncPointMigrationId = "027_SyncPointRegistry";
    public const string SyncPointMigrationName = "Synchronization point registry";
    public const string SchemaHistoryMigrationId = "028_SchemaUpdateHistory";
    public const string SchemaHistoryMigrationName = "Schema update history and cashbox structure";
    public const string UnifiedSchemaMigrationId = "029_UnifiedSchemaObjects";
    public const string UnifiedSchemaMigrationName = "Unified schema objects";
    public const string UnifiedChecksMigrationId = "030_UnifiedSchemaChecks";
    public const string UnifiedChecksMigrationName = "Unified schema checks";
    public const string ItemPriceUniquenessMigrationId = "031_ItemPriceUniqueness";
    public const string ItemPriceUniquenessMigrationName = "Item price default and branch uniqueness";
    public const string SaleLineProfitMigrationId = "032_SaleLineProfit";
    public const string SaleLineProfitMigrationName = "Sale line unit and quantity profit";
    public const string CashDrawerMigrationId = "033_CashDrawer";
    public const string CashDrawerMigrationName = "Cash drawer counts and denominations";
    public const string CashDrawerOpenCountMigrationId = "034_CashDrawerOpenCount";
    public const string CashDrawerOpenCountMigrationName = "Allow another cash drawer count after the first";
    // Approved by the owner on 21 November 2026. Back up XtraPOS_Central before publishing a release that adds a central migration.
    public const string PosDeviceSettingsMigrationId = "035_CentralPosDeviceSettings";
    public const string PosDeviceSettingsMigrationName = "Central POS device settings";
    // Approved by the owner on 22 November 2026. Back up XtraPOS_Central before publishing the release that adds this migration.
    public const string EmployeeCashErrorActionsMigrationId = "036_CentralEmployeeCashErrorActions";
    public const string EmployeeCashErrorActionsMigrationName = "Central employee cash error offset, settlement and deferral";
    // Approved by the owner on 22 November 2026. Back up XtraPOS_Central before publishing.
    public const string CustomerStarThresholdsMigrationId = "037_CentralCustomerStarThresholds";
    public const string CustomerStarThresholdsMigrationName = "Central customer star thresholds";
    // Approved by the owner on 22 November 2026. Back up XtraPOS_Central before publishing.
    public const string QuickItemsMigrationId = "038_CentralQuickItems";
    public const string QuickItemsMigrationName = "Central POS quick items";
    // Approved by the owner on 23 November 2026 (inventory module, phase 1). Back up XtraPOS_Central before publishing.
    public const string InventorySettingsMigrationId = "039_CentralInventorySettings";
    public const string InventorySettingsMigrationName = "Central inventory classification and schedule";
    // Approved by the owner on 24 November 2026 («نفذ مرحلة 3»). Tables only. Back up XtraPOS_Central before publishing.
    public const string InventoryRelayMigrationId = "040_CentralInventoryRelay";
    public const string InventoryRelayMigrationName = "Central copies of branch stock, counts, audits and corrections";
    // Approved by the owner on 24 November 2026 («نفذ كل ما تبقى دفعة واحدة»). Tables and one column. Back up first.
    public const string ShortagesMigrationId = "041_CentralShortages";
    public const string ShortagesMigrationName = "Shortages, follow-up, suppliers, custom inventories and receipt audits";
    // Owner decisions, 24 November 2026 («ادمج ونفذ»). One table and columns. Back up first.
    public const string StockMovementsMigrationId = "042_CentralStockMovements";
    public const string StockMovementsMigrationName = "Branch stock movements in real time and corrections by difference";
    // Deferred item executed on 24 November 2026 («ابحث عن كل ما أجلناه، نفذ»). Columns only.
    public const string ShortageSubstituteMigrationId = "043_CentralShortageSubstitute";
    public const string ShortageSubstituteMigrationName = "Substitute item on a shortage delete request";
    // Owner decision, 25 November 2026 («نفذ بدقة»): central is the quantity authority. Columns and one index. Back up first.
    public const string QuantityAuthorityMigrationId = "044_CentralQuantityAuthority";
    public const string QuantityAuthorityMigrationName = "Central quantity authority, counts posted on central first";
    // Owner decision, 25 November 2026: the audit is on shortage processing, answered yes/no. Columns only. Back up first.
    public const string AuditByTasksMigrationId = "045_CentralAuditByTasks";
    public const string AuditByTasksMigrationName = "Receipt audit on processed shortage tasks, answered yes or no";
    // Owner decision, 27 November 2026: «إظهار الكل» lists items that are not required, marked «غير مطلوب». Column only. Back up first.
    public const string ShortageShowAllMigrationId = "046_CentralShortageShowAll";
    public const string ShortageShowAllMigrationName = "Shortage runs keep items that are not required for show all";
    // Owner decision, 27 November 2026: speeds copied from Shop1/Shop2 are not recalculated. Column only. Back up first.
    public const string LegacySalesRateLockMigrationId = "047_CentralLegacySalesRateLock";
    public const string LegacySalesRateLockMigrationName = "Keep original item speeds on the central snapshot";
    public const string MobileDevicesMigrationId = "048_CentralMobileDevices";
    public const string MobileDevicesMigrationName = "Phones as follower devices registered on the central database";
    // Purchase invoices phase 1: the supplier ledger and the purchases permission. New table only. Back up first.
    public const string PurchasesMigrationId = "049_CentralPurchases";
    public const string PurchasesMigrationName = "Supplier ledger for purchase invoices approved on branch devices";
    // Company-wide purchase invoice numbers. New table only. Back up first.
    public const string PurchaseNumbersMigrationId = "050_CentralPurchaseNumbers";
    public const string PurchaseNumbersMigrationName = "Company-wide purchase invoice numbers";
    // Purchase invoices phase 2: supplier payments by cheque, banks, allocation to invoices. New tables, one column, one permission. Back up first.
    public const string SupplierPaymentsMigrationId = "051_CentralSupplierPayments";
    public const string SupplierPaymentsMigrationName = "Supplier cheque payments, banks and allocation to purchase invoices";
    // Item definition: attribute lists, item images, item audit columns, three permissions. Same SQL file as branch 063. Back up first.
    public const string ItemCatalogDefinitionsMigrationId = "052_CentralItemCatalogDefinitions";
    public const string ItemCatalogDefinitionsMigrationName = "Item attribute lists, item images and item create permissions";
    // Arabic price type names and the duplicate Retail type hidden. Same SQL file as branch 064. Back up first.
    public const string PriceTypeNamesMigrationId = "053_CentralPriceTypeNames";
    public const string PriceTypeNamesMigrationName = "Arabic price type names and hidden duplicate Retail type";
    // Unregistered account scanned at the counter, kept for the seller to add or link. Same SQL file as branch 065. Back up first.
    public const string MembershipCounterPendingMigrationId = "054_CentralMembershipCounterPending";
    public const string MembershipCounterPendingMigrationName = "Pending unregistered membership account at the counter";
    // Quantity is always known: unknown quantities become zero. Same SQL file as branch 066. Back up first.
    public const string QuantityAlwaysKnownMigrationId = "055_CentralQuantityAlwaysKnown";
    public const string QuantityAlwaysKnownMigrationName = "Unknown stock quantities become zero";
    // Stock transfers between branches (quantity only). Same SQL file as branch 067. Back up first.
    public const string StockTransfersMigrationId = "056_CentralStockTransfers";
    public const string StockTransfersMigrationName = "Stock transfers between branches";
    // Negative sale quantity returns the item inside the sale. Same SQL file as branch 068.
    public const string SaleReturnLinesMigrationId = "057_CentralSaleReturnLines";
    public const string SaleReturnLinesMigrationName = "Sale lines may have a negative quantity (return inside the sale)";
    // Cash transfers between POS points. New tables and one permission. Same SQL file as branch 069. Back up first.
    public const string CashTransfersMigrationId = "058_CentralCashTransfers";
    public const string CashTransfersMigrationName = "Cash transfers between POS points (send, receive, reject with return)";
    // Deferred amount on paper inside the cash drawer count. Same SQL file as branch 070.
    public const string CashDrawerDeferredMigrationId = "059_CentralCashDrawerDeferredAmount";
    public const string CashDrawerDeferredMigrationName = "Deferred amount on paper in the cash drawer count";
    // Card payments counted in the cash drawer as cash (option). Same SQL file as branch 071.
    public const string CashDrawerCardMigrationId = "060_CentralCashDrawerCardAmount";
    public const string CashDrawerCardMigrationName = "Card payments counted in the cash drawer as cash";
    // Operating expenses paid out of the cash drawer + destinations (central master data). Same SQL file as branch 072. Back up first.
    public const string CashExpensesMigrationId = "061_CentralCashExpenses";
    public const string CashExpensesMigrationName = "Operating expenses paid out of the cash drawer";
    // Expected drawer amount may be negative (transfers/expenses). Same SQL file as branch 073.
    public const string CashDrawerExpectedNegativeMigrationId = "062_CentralCashDrawerExpectedNegative";
    public const string CashDrawerExpectedNegativeMigrationName = "Cash drawer expected amount may be negative";
    // «التكاليف الثابتة» + variable cost history for the profit/loss report (central only, additive).
    public const string FinanceCostsMigrationId = "062_CentralFinanceCosts";
    public const string FinanceCostsMigrationName = "Fixed costs and cost history for the profit/loss report";
    // «المساعد الذكي»: API key per business + log of every AI call and write (central only, additive).
    public const string AiAssistantMigrationId = "063_CentralAiAssistant";
    public const string AiAssistantMigrationName = "AI assistant settings and activity log";
    // Budgets (ميزانية) paid out of the cash drawer + destinations (central master data). Same SQL file as branch 074.
    public const string CashBudgetsMigrationId = "064_CentralCashBudgets";
    public const string CashBudgetsMigrationName = "Budgets paid out of the cash drawer";
    // Archive of legacy Shop1/Shop2/swstore sales (history only: no stock, quantities or sales rates). Filled by
    // database/central/legacy-sales scripts. Additive, central only.
    public const string LegacySalesArchiveMigrationId = "065_CentralLegacySalesArchive";
    public const string LegacySalesArchiveMigrationName = "Archive of legacy sales (Shop1, Shop2, swstore)";
    // Purchase invoices entered on a follower point with no database of its own (it works on central directly).
    // Same SQL files as branch 060 and 061: new tables only, safe to run again. Back up first.
    public const string FollowerPurchaseInvoicesMigrationId = "066_CentralFollowerPurchaseInvoices";
    public const string FollowerPurchaseInvoicesMigrationName = "Purchase invoices entered on follower points (same tables as branch 060)";
    public const string FollowerPurchaseDocumentNumberMigrationId = "067_CentralFollowerPurchaseDocumentNumber";
    public const string FollowerPurchaseDocumentNumberMigrationName = "Company purchase invoice number on follower invoices (same as branch 061)";
    public const string MembershipRoutingMigrationId = "068_CentralMembershipRoutingRules";
    public const string MembershipRoutingMigrationName = "Membership verification routing rules";
    // «عكس النفقة»: negative reversal rows in CashExpenses. Same SQL file as branch 076. Back up first.
    public const string CashExpenseReversalsMigrationId = "069_CentralCashExpenseReversals";
    public const string CashExpenseReversalsMigrationName = "Cash expense reversals";
    // Supplier history from legacy swstore in the normal purchase tables: marker columns, cash/prepaid payments,
    // Adjustment ledger entries, legacy return lines. Nullable columns and rebuilt CHECKs only. Back up first.
    public const string LegacySupplierImportMigrationId = "070_CentralLegacySupplierImport";
    public const string LegacySupplierImportMigrationName = "Legacy supplier history markers (swstore invoices, payments, ledger)";

    // «توجيه التحقق» log relayed from branches (report «التدقيق والمراجعة ← التحقق»). Same SQL file as branch 077. New table only.
    public const string MembershipRoutingEventsMigrationId = "071_CentralMembershipRoutingEvents";
    public const string MembershipRoutingEventsMigrationName = "Membership verification routing log";

    // Supervisor can add and deactivate items. Same SQL file as branch 078. Permission rows only.
    public const string SupervisorItemCreateMigrationId = "072_CentralSupervisorItemCreate";
    public const string SupervisorItemCreateMigrationName = "Supervisor can add and deactivate items";

    // «عكس الحركة» للميزانيات: negative reversal rows in CashBudgets. Same SQL file as branch 079. Additive.
    public const string CashBudgetReversalsMigrationId = "073_CentralCashBudgetReversals";
    public const string CashBudgetReversalsMigrationName = "Cash budget reversals";

    // «أجهزة الشركة» في شاشة الترخيص: نقطة موقوفة (Status Stopped) وآخر موظف دخل على الموبايل. CHECK + nullable columns.
    public const string DeviceAdminMigrationId = "074_CentralDeviceAdmin";
    public const string DeviceAdminMigrationName = "Device admin: stopped points and last phone user";

    // نوع جرد الجرار (استلام شيفت / إنهاء شيفت / دوري). Same SQL file as branch 080. Additive.
    public const string CashDrawerCountTypeMigrationId = "075_CentralCashDrawerCountType";
    public const string CashDrawerCountTypeMigrationName = "Cash drawer count type";

    // تحويل البضاعة يُستلم من النقطة التي اختارها المرسِل فقط (قرار المالك 17 ديسمبر 2026). Nullable columns.
    public const string StockTransferPointMigrationId = "076_CentralStockTransferPoint";
    public const string StockTransferPointMigrationName = "Stock transfer receiving point";

    // «تحديد المواقع»: موقع كل فرع على الخريطة لتحذير الجرد من فرع آخر (المالك 17 ديسمبر 2026). Nullable columns.
    public const string BranchLocationMigrationId = "077_CentralBranchLocation";
    public const string BranchLocationMigrationName = "Branch map location";

    // «دفع التجار»: نقدي / شيك / شيك خارجي، دفاتر الشيكات، وصورة الشيك (طلب المالك 17 ديسمبر 2026). Additive.
    public const string SupplierPaymentMethodsMigrationId = "078_CentralSupplierPaymentMethods";
    public const string SupplierPaymentMethodsMigrationName = "Supplier payment methods, cheque books and images";

    // وجهة النفقة الثابتة «دفع تاجر» للدفعات النقدية من الجرار. Same SQL file as branch 081.
    public const string SupplierCashPaymentsMigrationId = "079_CentralSupplierCashPayments";
    public const string SupplierCashPaymentsMigrationName = "Supplier cash payments drawer destination";

    // «صلاحيات» لكل موظف: «مشاهدة الأرباح» + UserPermissionOverrides. Same SQL file as branch 082. Additive.
    public const string UserPermissionOverridesMigrationId = "080_CentralUserPermissionOverrides";
    public const string UserPermissionOverridesMigrationName = "Per-employee permissions (view profit)";

    // «نقاط تحويل المال»: كل نقطة تُفعَّل للإرسال و/أو الاستقبال من الإعدادات؛ النقطة الجديدة غير فعّالة (المالك 17 ديسمبر 2026).
    // New table; existing points seeded ON for both. Additive.
    public const string CashTransferPointsMigrationId = "081_CentralCashTransferPoints";
    public const string CashTransferPointsMigrationName = "Cash transfer points (send/receive switches)";
    // «بطاقة العضوية في المحفظة»: مزوّد Wallet + جدول تصميم البطاقة. Same SQL file as branch 083. Additive.
    public const string MembershipWalletCardsMigrationId = "082_CentralMembershipWalletCards";
    public const string MembershipWalletCardsMigrationName = "Membership wallet cards";
    public const string MembershipCardIconsMigrationId = "083_CentralMembershipCardIcons";
    public const string MembershipCardIconsMigrationName = "Membership card icons";
    // أرقام الطلب العالمية: متوسط الطلب على أيام التوفر، مخزون الأمان، مدة التوريد (المالك 19 ديسمبر 2026). Central only. Additive.
    public const string ReorderStatsMigrationId = "084_CentralReorderStats";
    public const string ReorderStatsMigrationName = "Reorder statistics (in-stock demand, safety stock, lead time)";
    // «الأصناف السرية»: الكمية القصوى لكل صنف يُجرد يومياً، والإنذار عند تجاوزها (المالك 19 ديسمبر 2026). Central only. Additive.
    public const string SecretItemsMigrationId = "085_CentralSecretItems";
    public const string SecretItemsMigrationName = "Secret items daily count and maximum quantity";
    // «مرتجع للتاجر»: أسطر شراء سالبة مربوطة بفواتيرها، وقيود «مرتجع» في دفتر التاجر (المالك 19 ديسمبر 2026). Same SQL file as branch 085. Additive.
    public const string PurchaseReturnsMigrationId = "086_CentralPurchaseReturns";
    public const string PurchaseReturnsMigrationName = "Purchase returns to the supplier (linked return lines and ledger rows)";
    // «تقييم الموظفين»: فحوص التدقيق وسجلها واعتماد العلامة الشهرية (دليل التدقيق المالي، 19 ديسمبر 2026). Central only. Additive.
    public const string StaffAuditMigrationId = "087_CentralStaffAudit";
    public const string StaffAuditMigrationName = "Staff audit checks, history and monthly score approvals";
    // «أهداف البائعين» و«ملاحظات الزبائن» (المالك 19 ديسمبر 2026). Central only. Additive.
    public const string SalesTargetsMigrationId = "088_CentralSalesTargets";
    public const string SalesTargetsMigrationName = "Sales targets and customer feedback";
    // «نقد ووصولات»: جزء الوصولات من كل تحويل مال وميزانية (المالك 20 ديسمبر 2026). Same SQL file as branch 086. Additive.
    public const string CashReceiptsSplitMigrationId = "089_CentralCashReceiptsSplit";
    public const string CashReceiptsSplitMigrationName = "Cash and receipts parts of money transfers and budgets";
    // «التكلفة قبل» في فاتورة الشراء: آخر تكلفة شراء للصنف بوحدة السطر (المالك 20 ديسمبر 2026). Same SQL file as branch 087. Additive.
    public const string PurchasePreviousCostMigrationId = "090_CentralPurchasePreviousCost";
    public const string PurchasePreviousCostMigrationName = "Previous purchase cost on purchase invoice lines";
    // وجهة النفقة الثابتة «سلفة على الراتب الشهري» (المالك 23 ديسمبر 2026). Same SQL file as branch 088. One seed row.
    public const string SalaryAdvanceDestinationMigrationId = "091_CentralSalaryAdvanceDestination";
    public const string SalaryAdvanceDestinationMigrationName = "Fixed salary advance expense destination";

    // «الدوام»: دخول الموظف وخروجه من التطبيق (المالك 23 ديسمبر 2026). Same SQL file as branch 089. New tables.
    public const string AttendanceMigrationId = "092_CentralAttendance";
    public const string AttendanceMigrationName = "Staff attendance (clock in and out)";
    // التحقق والاستراحات ورمز الدوام وإثبات الطلب. نفس الملف على المركز (094) والفرع (091). إضافي.
    public const string AttendanceChecksMigrationId = "094_CentralAttendanceChecks";
    public const string AttendanceChecksMigrationName = "Attendance breaks, optional punch checks, personal code and request evidence";
    // مجموعات الدوام وتاريخ سريان إعداداته. Same SQL file as branch 090. Additive.
    public const string AttendancePoliciesMigrationId = "093_CentralAttendancePolicies";
    public const string AttendancePoliciesMigrationName = "Attendance groups and effective dates";
    // «طبيعة العمل»: راتب شهري أو أجر ساعة لكل موظف. Same SQL file as branch 092. New table.
    public const string StaffPayMigrationId = "095_CentralStaffPay";
    public const string StaffPayMigrationName = "Staff pay (monthly salary or hourly rate)";
    // «العروض والحزم» وما بيع منها، ومقياس «عدد العروض المبيوعة». Same SQL file as branch 093.
    public const string BundleOffersMigrationId = "096_CentralBundleOffers";
    public const string BundleOffersMigrationName = "Bundle offers, offers sold per sale, and the offer-count seller target";
    // أرقام واتساب المربوطة بالزبون. Same SQL file as branch 094. New table.
    public const string CustomerWhatsAppNumbersMigrationId = "097_CentralCustomerWhatsAppNumbers";
    public const string CustomerWhatsAppNumbersMigrationName = "Customer WhatsApp numbers";
    // موبايل الموظف لدخوله برسالة واتساب. على المركز وحده.
    public const string UserMobilePhonesMigrationId = "098_CentralUserMobilePhones";
    public const string UserMobilePhonesMigrationName = "Employee mobile numbers for WhatsApp sign-in";
    // «سجل المهمات اليومية». Same SQL file as branch 095. New tables.
    public const string DailyTasksMigrationId = "099_CentralDailyTasks";
    public const string DailyTasksMigrationName = "Daily tasks (templates, daily items, events)";
    // المرحلة الثانية: الصور والاعتماد والمهمة الطارئة. Same SQL file as branch 096.
    public const string DailyTaskProofMigrationId = "100_CentralDailyTaskProof";
    public const string DailyTaskProofMigrationName = "Daily task photos, review and exceptions";
    // المرحلة الثالثة: قرار المسؤول على ملخص الوردية. Same SQL file as branch 097.
    public const string DailyTaskShiftsMigrationId = "101_CentralDailyTaskShifts";
    public const string DailyTaskShiftsMigrationName = "Daily task shift summary review";
    // رفع ملف الإثبات على أجزاء. Same SQL file as branch 098.
    public const string DailyTaskFilePartsMigrationId = "102_CentralDailyTaskFileParts";
    public const string DailyTaskFilePartsMigrationName = "Daily task proof upload in parts";
    // «جعفر»: محادثات المدير وذاكرته والسقف الشهري (المالك 27 ديسمبر 2026). Central only. Additive.
    public const string JaafarChatMigrationId = "103_CentralJaafarChat";
    public const string JaafarChatMigrationName = "Jaafar assistant chats, memory and monthly cap";
    public const string PayrollMigrationId = "104_CentralPayroll";
    public const string PayrollMigrationName = "Payroll slips, payments, advances and receipts";
    // أوامر «جعفر» بموافقة المدير، وسجلها والتراجع عنها. Central only. Additive.
    public const string JaafarCommandsMigrationId = "105_CentralJaafarCommands";
    public const string JaafarCommandsMigrationName = "Jaafar assistant approved commands";
    public const string PayrollPoliciesMigrationId = "106_CentralPayrollPolicies";
    public const string PayrollPoliciesMigrationName = "Payroll absence and leave rules, legacy payroll archive";
    // «جعفر» للموظفين: من يستعمله ورصيده ومدته، وطلباتهم التي تنتظر المدير. Central only. Additive.
    public const string JaafarStaffMigrationId = "107_CentralJaafarStaff";
    public const string JaafarStaffMigrationName = "Jaafar assistant staff access and requests";
    // تنبيه من يبيع ولم يسجل حضوره، على جواله. نفس الملف على الفرع. Additive.
    public const string StaffPushMigrationId = "108_CentralStaffPush";
    public const string StaffPushMigrationName = "Staff phone notifications and unregistered attendance sale notices";
    // نسخة القراءة من فواتير الشراء المثبّتة في الأجهزة المستقلة، لبطاقة «تكلفة صنف». Central only. Additive.
    public const string PurchaseMirrorMigrationId = "109_CentralPurchaseMirror";
    public const string PurchaseMirrorMigrationName = "Read copy of purchase invoices approved on standalone branch devices";
    // سجل «طباعة الباركود» للأجهزة التابعة. نفس ملف الفرع (102). Additive.
    public const string LabelPrintJobsMigrationId = "110_CentralLabelPrintJobs";
    public const string LabelPrintJobsMigrationName = "Barcode label print log";
    // «جعفر» يقرأ كل البيانات لموظف يختاره المالك. Central only. Additive.
    public const string JaafarFullDataMigrationId = "111_CentralJaafarFullData";
    public const string JaafarFullDataMigrationName = "Jaafar assistant full data reading for chosen staff";
    // خطة الشراء التي يعرضها «جعفر». Central only. Additive.
    public const string PurchasePlansMigrationId = "112_CentralPurchasePlans";
    public const string PurchasePlansMigrationName = "Purchase plans shown by the Jaafar assistant";

    // ما اتفق عليه المدير خارج البرنامج، يقرؤه «جعفر». Central only. Additive.
    public const string AiBriefingsMigrationId = "113_CentralAiBriefings";
    public const string AiBriefingsMigrationName = "Owner decisions read by the Jaafar assistant";

    private static readonly (string Id, string Name, string Resource)[] Migrations =
    [
        (MigrationId, MigrationName, "XtraPOS.Api.Data.Central.Migrations.001_CentralFoundation.sql"),
        (OwnershipMigrationId, OwnershipMigrationName, "XtraPOS.Api.Data.Central.Migrations.002_ItemOwnership.sql"),
        (BranchCodeMigrationId, BranchCodeMigrationName, "XtraPOS.Api.Data.Central.Migrations.003_BranchCodeUniqueness.sql"),
        (UserAdministrationMigrationId, UserAdministrationMigrationName, "XtraPOS.Api.Data.Central.Migrations.004_UserAdministration.sql"),
        (CustomerMasterMigrationId, CustomerMasterMigrationName, "XtraPOS.Api.Data.Central.Migrations.005_CustomerMaster.sql"),
        (ArabicSearchMigrationId, ArabicSearchMigrationName, "XtraPOS.Api.Data.Central.Migrations.006_ArabicSearchKeys.sql"),
        (CustomerVerificationMigrationId, CustomerVerificationMigrationName, "XtraPOS.Api.Data.Central.Migrations.007_CustomerVerificationAndSpecialPrices.sql"),
        (TwilioVerificationMigrationId, TwilioVerificationMigrationName, "XtraPOS.Api.Data.Central.Migrations.008_TwilioPhoneVerification.sql"),
        (RegistrationVerificationMigrationId, RegistrationVerificationMigrationName, "XtraPOS.Api.Data.Central.Migrations.009_RegistrationPhoneVerification.sql"),
        (QuantitySpecialPriceMigrationId, QuantitySpecialPriceMigrationName, "XtraPOS.Api.Data.Central.Migrations.010_QuantitySpecialPrices.sql"),
        (CustomerCreditMigrationId, CustomerCreditMigrationName, "XtraPOS.Api.Data.Central.Migrations.011_CustomerCredit.sql"),
        (CreditCollectionMigrationId, CreditCollectionMigrationName, "XtraPOS.Api.Data.Central.Migrations.012_CreditCollections.sql"),
        (ReceivableSaleNumberMigrationId, ReceivableSaleNumberMigrationName, "XtraPOS.Api.Data.Central.Migrations.013_ReceivableSaleNumber.sql"),
        (CreditReversalMigrationId, CreditReversalMigrationName, "XtraPOS.Api.Data.Central.Migrations.014_CreditReversals.sql"),
        (CentralPosMigrationId, CentralPosMigrationName, "XtraPOS.Api.Data.Central.Migrations.015_CentralPosAndBranchSql.sql"),
        (CustomerReferenceMigrationId, CustomerReferenceMigrationName, "XtraPOS.Api.Data.Central.Migrations.016_CustomerReferenceData.sql"),
        (CustomerReferenceRetryMigrationId, CustomerReferenceRetryMigrationName, "XtraPOS.Api.Data.Central.Migrations.017_CustomerReferenceDataRetry.sql"),
        (StagingBusinessReferenceMigrationId, StagingBusinessReferenceMigrationName, "XtraPOS.Api.Data.Central.Migrations.018_StagingSmokerWorldReference.sql"),
        (SmartMembershipMigrationId, SmartMembershipMigrationName, "XtraPOS.Api.Data.Central.Migrations.019_SmartMembership.sql"),
        (MembershipAuthMigrationId, MembershipAuthMigrationName, "XtraPOS.Api.Data.Central.Migrations.020_MembershipAuthAttempts.sql"),
        (CustomerReferenceForBusinessMigrationId, CustomerReferenceForBusinessMigrationName, "XtraPOS.Api.Data.Central.Migrations.021_CustomerReferenceForExistingBusiness.sql"),
        (MembershipPendingEnrollmentMigrationId, MembershipPendingEnrollmentMigrationName, "XtraPOS.Api.Data.Central.Migrations.022_MembershipPendingEnrollment.sql"),
        (MembershipDisplayMigrationId, MembershipDisplayMigrationName, "XtraPOS.Api.Data.Central.Migrations.023_MembershipDisplayAndException.sql"),
        (MembershipCounterMigrationId, MembershipCounterMigrationName, "XtraPOS.Api.Data.Central.Migrations.024_MembershipCounterCode.sql"),
        (MembershipCounterDayMigrationId, MembershipCounterDayMigrationName, "XtraPOS.Api.Data.Central.Migrations.025_MembershipCounterDay.sql"),
        (CreditFinancialEventMigrationId, CreditFinancialEventMigrationName, "XtraPOS.Api.Data.Central.Migrations.026_CreditFinancialEvents.sql"),
        (SyncPointMigrationId, SyncPointMigrationName, "XtraPOS.Api.Data.Central.Migrations.027_SyncPointRegistry.sql"),
        (SchemaHistoryMigrationId, SchemaHistoryMigrationName, "XtraPOS.Api.Data.Central.Migrations.028_SchemaUpdateHistory.sql"),
        (UnifiedSchemaMigrationId, UnifiedSchemaMigrationName, "XtraPOS.Api.Data.Central.Migrations.029_UnifiedSchemaObjects.sql"),
        (UnifiedChecksMigrationId, UnifiedChecksMigrationName, "XtraPOS.Api.Data.Central.Migrations.030_UnifiedSchemaChecks.sql"),
        (ItemPriceUniquenessMigrationId, ItemPriceUniquenessMigrationName, "XtraPOS.Api.Data.Central.Migrations.031_ItemPriceUniqueness.sql"),
        (SaleLineProfitMigrationId, SaleLineProfitMigrationName, "XtraPOS.Api.Data.Central.Migrations.032_SaleLineProfit.sql"),
        (CashDrawerMigrationId, CashDrawerMigrationName, "XtraPOS.Api.Data.Central.Migrations.033_CashDrawer.sql"),
        (CashDrawerOpenCountMigrationId, CashDrawerOpenCountMigrationName, "XtraPOS.Api.Data.Central.Migrations.034_CashDrawerOpenCount.sql"),
        (PosDeviceSettingsMigrationId, PosDeviceSettingsMigrationName, "XtraPOS.Api.Data.Central.Migrations.035_CentralPosDeviceSettings.sql"),
        (EmployeeCashErrorActionsMigrationId, EmployeeCashErrorActionsMigrationName, "XtraPOS.Api.Data.Central.Migrations.036_CentralEmployeeCashErrorActions.sql"),
        (CustomerStarThresholdsMigrationId, CustomerStarThresholdsMigrationName, "XtraPOS.Api.Data.Central.Migrations.037_CentralCustomerStarThresholds.sql"),
        (QuickItemsMigrationId, QuickItemsMigrationName, "XtraPOS.Api.Data.Central.Migrations.038_CentralQuickItems.sql"),
        (InventorySettingsMigrationId, InventorySettingsMigrationName, "XtraPOS.Api.Data.Central.Migrations.039_CentralInventorySettings.sql"),
        (InventoryRelayMigrationId, InventoryRelayMigrationName, "XtraPOS.Api.Data.Central.Migrations.040_CentralInventoryRelay.sql"),
        (ShortagesMigrationId, ShortagesMigrationName, "XtraPOS.Api.Data.Central.Migrations.041_CentralShortages.sql"),
        (StockMovementsMigrationId, StockMovementsMigrationName, "XtraPOS.Api.Data.Central.Migrations.042_CentralStockMovements.sql"),
        (ShortageSubstituteMigrationId, ShortageSubstituteMigrationName, "XtraPOS.Api.Data.Central.Migrations.043_CentralShortageSubstitute.sql"),
        (QuantityAuthorityMigrationId, QuantityAuthorityMigrationName, "XtraPOS.Api.Data.Central.Migrations.044_CentralQuantityAuthority.sql"),
        (AuditByTasksMigrationId, AuditByTasksMigrationName, "XtraPOS.Api.Data.Central.Migrations.045_CentralAuditByTasks.sql"),
        (ShortageShowAllMigrationId, ShortageShowAllMigrationName, "XtraPOS.Api.Data.Central.Migrations.046_CentralShortageShowAll.sql"),
        (LegacySalesRateLockMigrationId, LegacySalesRateLockMigrationName, "XtraPOS.Api.Data.Central.Migrations.047_CentralLegacySalesRateLock.sql"),
        (MobileDevicesMigrationId, MobileDevicesMigrationName, "XtraPOS.Api.Data.Central.Migrations.048_CentralMobileDevices.sql"),
        (PurchasesMigrationId, PurchasesMigrationName, "XtraPOS.Api.Data.Central.Migrations.049_CentralPurchases.sql"),
        (PurchaseNumbersMigrationId, PurchaseNumbersMigrationName, "XtraPOS.Api.Data.Central.Migrations.050_CentralPurchaseNumbers.sql"),
        (SupplierPaymentsMigrationId, SupplierPaymentsMigrationName, "XtraPOS.Api.Data.Central.Migrations.051_CentralSupplierPayments.sql"),
        (ItemCatalogDefinitionsMigrationId, ItemCatalogDefinitionsMigrationName, "XtraPOS.Api.Data.Shared.ItemCatalogDefinitions.sql"),
        (PriceTypeNamesMigrationId, PriceTypeNamesMigrationName, "XtraPOS.Api.Data.Shared.PriceTypeNames.sql"),
        (MembershipCounterPendingMigrationId, MembershipCounterPendingMigrationName, "XtraPOS.Api.Data.Shared.MembershipCounterPending.sql"),
        (QuantityAlwaysKnownMigrationId, QuantityAlwaysKnownMigrationName, "XtraPOS.Api.Data.Shared.QuantityAlwaysKnown.sql"),
        (StockTransfersMigrationId, StockTransfersMigrationName, "XtraPOS.Api.Data.Shared.StockTransfers.sql"),
        (SaleReturnLinesMigrationId, SaleReturnLinesMigrationName, "XtraPOS.Api.Data.Shared.SaleReturnLines.sql"),
        (CashTransfersMigrationId, CashTransfersMigrationName, "XtraPOS.Api.Data.Shared.CashTransfers.sql"),
        (CashDrawerDeferredMigrationId, CashDrawerDeferredMigrationName, "XtraPOS.Api.Data.Shared.CashDrawerDeferredAmount.sql"),
        (CashDrawerCardMigrationId, CashDrawerCardMigrationName, "XtraPOS.Api.Data.Shared.CashDrawerCardAmount.sql"),
        (CashExpensesMigrationId, CashExpensesMigrationName, "XtraPOS.Api.Data.Shared.CashExpenses.sql"),
        (CashDrawerExpectedNegativeMigrationId, CashDrawerExpectedNegativeMigrationName, "XtraPOS.Api.Data.Shared.CashDrawerExpectedNegative.sql"),
        (FinanceCostsMigrationId, FinanceCostsMigrationName, "XtraPOS.Api.Data.Central.Migrations.062_CentralFinanceCosts.sql"),
        (AiAssistantMigrationId, AiAssistantMigrationName, "XtraPOS.Api.Data.Central.Migrations.063_CentralAiAssistant.sql"),
        (CashBudgetsMigrationId, CashBudgetsMigrationName, "XtraPOS.Api.Data.Shared.CashBudgets.sql"),
        (LegacySalesArchiveMigrationId, LegacySalesArchiveMigrationName, "XtraPOS.Api.Data.Central.Migrations.065_CentralLegacySalesArchive.sql"),
        (FollowerPurchaseInvoicesMigrationId, FollowerPurchaseInvoicesMigrationName, "XtraPOS.Api.Data.Migrations.060_PurchaseInvoices.sql"),
        (FollowerPurchaseDocumentNumberMigrationId, FollowerPurchaseDocumentNumberMigrationName, "XtraPOS.Api.Data.Migrations.061_PurchaseDocumentNumber.sql"),
        (MembershipRoutingMigrationId, MembershipRoutingMigrationName, "XtraPOS.Api.Data.Shared.MembershipRoutingRules.sql"),
        (CashExpenseReversalsMigrationId, CashExpenseReversalsMigrationName, "XtraPOS.Api.Data.Shared.CashExpenseReversals.sql"),
        (LegacySupplierImportMigrationId, LegacySupplierImportMigrationName, "XtraPOS.Api.Data.Central.Migrations.070_CentralLegacySupplierImport.sql"),
        (MembershipRoutingEventsMigrationId, MembershipRoutingEventsMigrationName, "XtraPOS.Api.Data.Shared.MembershipRoutingEvents.sql"),
        (SupervisorItemCreateMigrationId, SupervisorItemCreateMigrationName, "XtraPOS.Api.Data.Shared.SupervisorItemCreate.sql"),
        (CashBudgetReversalsMigrationId, CashBudgetReversalsMigrationName, "XtraPOS.Api.Data.Shared.CashBudgetReversals.sql"),
        (DeviceAdminMigrationId, DeviceAdminMigrationName, "XtraPOS.Api.Data.Central.Migrations.074_CentralDeviceAdmin.sql"),
        (CashDrawerCountTypeMigrationId, CashDrawerCountTypeMigrationName, "XtraPOS.Api.Data.Shared.CashDrawerCountType.sql"),
        (StockTransferPointMigrationId, StockTransferPointMigrationName, "XtraPOS.Api.Data.Central.Migrations.076_CentralStockTransferPoint.sql"),
        (BranchLocationMigrationId, BranchLocationMigrationName, "XtraPOS.Api.Data.Central.Migrations.077_CentralBranchLocation.sql"),
        (SupplierPaymentMethodsMigrationId, SupplierPaymentMethodsMigrationName, "XtraPOS.Api.Data.Central.Migrations.078_CentralSupplierPaymentMethods.sql"),
        (SupplierCashPaymentsMigrationId, SupplierCashPaymentsMigrationName, "XtraPOS.Api.Data.Shared.SupplierCashPayments.sql"),
        (UserPermissionOverridesMigrationId, UserPermissionOverridesMigrationName, "XtraPOS.Api.Data.Shared.UserPermissionOverrides.sql"),
        (CashTransferPointsMigrationId, CashTransferPointsMigrationName, "XtraPOS.Api.Data.Central.Migrations.081_CentralCashTransferPoints.sql"),
        (MembershipWalletCardsMigrationId, MembershipWalletCardsMigrationName, "XtraPOS.Api.Data.Shared.MembershipWalletCards.sql"),
        (MembershipCardIconsMigrationId, MembershipCardIconsMigrationName, "XtraPOS.Api.Data.Shared.MembershipCardIcons.sql"),
        (ReorderStatsMigrationId, ReorderStatsMigrationName, "XtraPOS.Api.Data.Central.Migrations.084_CentralReorderStats.sql"),
        (SecretItemsMigrationId, SecretItemsMigrationName, "XtraPOS.Api.Data.Central.Migrations.085_CentralSecretItems.sql"),
        (PurchaseReturnsMigrationId, PurchaseReturnsMigrationName, "XtraPOS.Api.Data.Shared.PurchaseReturns.sql"),
        (StaffAuditMigrationId, StaffAuditMigrationName, "XtraPOS.Api.Data.Central.Migrations.087_CentralStaffAudit.sql"),
        (SalesTargetsMigrationId, SalesTargetsMigrationName, "XtraPOS.Api.Data.Central.Migrations.088_CentralSalesTargets.sql"),
        (CashReceiptsSplitMigrationId, CashReceiptsSplitMigrationName, "XtraPOS.Api.Data.Shared.CashReceiptsSplit.sql"),
        (PurchasePreviousCostMigrationId, PurchasePreviousCostMigrationName, "XtraPOS.Api.Data.Shared.PurchasePreviousCost.sql"),
        (SalaryAdvanceDestinationMigrationId, SalaryAdvanceDestinationMigrationName, "XtraPOS.Api.Data.Shared.SalaryAdvanceDestination.sql"),
        (AttendanceMigrationId, AttendanceMigrationName, "XtraPOS.Api.Data.Shared.StaffAttendance.sql"),
        (AttendancePoliciesMigrationId, AttendancePoliciesMigrationName, "XtraPOS.Api.Data.Shared.StaffAttendancePolicies.sql"),
        (AttendanceChecksMigrationId, AttendanceChecksMigrationName, "XtraPOS.Api.Data.Shared.StaffAttendanceChecks.sql"),
        (StaffPayMigrationId, StaffPayMigrationName, "XtraPOS.Api.Data.Shared.StaffPay.sql"),
        (BundleOffersMigrationId, BundleOffersMigrationName, "XtraPOS.Api.Data.Shared.BundleOffers.sql"),
        (CustomerWhatsAppNumbersMigrationId, CustomerWhatsAppNumbersMigrationName, "XtraPOS.Api.Data.Shared.CustomerWhatsAppNumbers.sql"),
        (UserMobilePhonesMigrationId, UserMobilePhonesMigrationName, "XtraPOS.Api.Data.Shared.UserMobilePhones.sql"),
        (DailyTasksMigrationId, DailyTasksMigrationName, "XtraPOS.Api.Data.Shared.DailyTasks.sql"),
        (DailyTaskProofMigrationId, DailyTaskProofMigrationName, "XtraPOS.Api.Data.Shared.DailyTaskProof.sql"),
        (DailyTaskShiftsMigrationId, DailyTaskShiftsMigrationName, "XtraPOS.Api.Data.Shared.DailyTaskShifts.sql"),
        (DailyTaskFilePartsMigrationId, DailyTaskFilePartsMigrationName, "XtraPOS.Api.Data.Shared.DailyTaskFileParts.sql"),
        (JaafarChatMigrationId, JaafarChatMigrationName, "XtraPOS.Api.Data.Central.Migrations.103_CentralJaafarChat.sql"),
        (PayrollMigrationId, PayrollMigrationName, "XtraPOS.Api.Data.Shared.Payroll.sql"),
        (JaafarCommandsMigrationId, JaafarCommandsMigrationName, "XtraPOS.Api.Data.Central.Migrations.105_CentralJaafarCommands.sql"),
        (PayrollPoliciesMigrationId, PayrollPoliciesMigrationName, "XtraPOS.Api.Data.Shared.PayrollPolicies.sql"),
        (JaafarStaffMigrationId, JaafarStaffMigrationName, "XtraPOS.Api.Data.Central.Migrations.107_CentralJaafarStaff.sql"),
        (StaffPushMigrationId, StaffPushMigrationName, "XtraPOS.Api.Data.Shared.StaffPush.sql"),
        (PurchaseMirrorMigrationId, PurchaseMirrorMigrationName, "XtraPOS.Api.Data.Central.Migrations.109_CentralPurchaseMirror.sql"),
        (LabelPrintJobsMigrationId, LabelPrintJobsMigrationName, "XtraPOS.Api.Data.Shared.LabelPrintJobs.sql"),
        (JaafarFullDataMigrationId, JaafarFullDataMigrationName, "XtraPOS.Api.Data.Central.Migrations.111_CentralJaafarFullData.sql"),
        (PurchasePlansMigrationId, PurchasePlansMigrationName, "XtraPOS.Api.Data.Central.Migrations.112_CentralPurchasePlans.sql"),
        (AiBriefingsMigrationId, AiBriefingsMigrationName, "XtraPOS.Api.Data.Central.Migrations.113_CentralAiBriefings.sql"),
    ];

    private static readonly string ApplicationVersion =
        typeof(CentralMigrationRunner).Assembly.GetName().Version?.ToString(3) ?? "0.3.0";

    public async Task ApplyAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var applied = await ReadAppliedAsync(connection, transaction, cancellationToken);
        foreach (var migration in Migrations)
        {
            if (applied.Contains(migration.Id))
            {
                continue;
            }

            var sql = ReadSql(migration.Resource);
            await using (var command = new SqlCommand(sql, connection, transaction))
            {
                command.CommandTimeout = 120;
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var insert = new SqlCommand(
                """
                INSERT INTO dbo.DatabaseSchemaHistory (MigrationID, MigrationName, ApplicationVersion, AppliedAt)
                VALUES (@id, @name, @version, SYSUTCDATETIME());
                """,
                connection,
                transaction);
            insert.Parameters.Add("@id", SqlDbType.NVarChar, 100).Value = migration.Id;
            insert.Parameters.Add("@name", SqlDbType.NVarChar, 200).Value = migration.Name;
            insert.Parameters.Add("@version", SqlDbType.NVarChar, 50).Value = ApplicationVersion;
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        await ArabicSearchKeyBackfill.ApplyAsync(connection, cancellationToken);
    }

    private static async Task<HashSet<string>> ReadAppliedAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        var applied = new HashSet<string>(StringComparer.Ordinal);
        await using var exists = new SqlCommand(
            "SELECT OBJECT_ID(N'dbo.DatabaseSchemaHistory', N'U');",
            connection,
            transaction);
        if (await exists.ExecuteScalarAsync(cancellationToken) is null or DBNull)
        {
            return applied;
        }

        await using var command = new SqlCommand(
            "SELECT MigrationID FROM dbo.DatabaseSchemaHistory;",
            connection,
            transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            applied.Add(reader.GetString(0));
        }

        return applied;
    }

    private static string ReadSql(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Missing migration resource {name}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
