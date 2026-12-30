using System.Data;
using System.Reflection;
using Microsoft.Data.SqlClient;
using XtraPOS.Api.Catalog;

namespace XtraPOS.Api.Data.Migrations;

public sealed class MigrationRunner(SqlConnectionFactory connections, ILogger<MigrationRunner> logger)
{
    public const string InitialMigrationId = "001_InitialSchema";
    public const string InitialMigrationName = "Initial branch schema";
    public const string UsersMigrationId = "002_UsersRolesPermissions";
    public const string UsersMigrationName = "Users roles and permissions";
    public const string RolesMigrationId = "003_NormalizeSystemRoles";
    public const string RolesMigrationName = "Normalize system roles";
    public const string ItemsMigrationId = "004_ItemsInventoryFoundation";
    public const string ItemsMigrationName = "Items inventory foundation";
    public const string CatalogMigrationId = "005_CatalogModelRefinement";
    public const string CatalogMigrationName = "Catalog model refinement";
    public const string OwnershipMigrationId = "006_InventoryOwnership";
    public const string OwnershipMigrationName = "Inventory ownership";
    public const string SkuQuantityMigrationId = "007_RemoveSkuOnHandQuantity";
    public const string SkuQuantityMigrationName = "Remove SKU on-hand quantity";
    public const string ItemsViewMigrationId = "008_ItemsViewPermission";
    public const string ItemsViewMigrationName = "Items view permission";
    public const string ImportHistoryMigrationId = "009_DataImportHistory";
    public const string ImportHistoryMigrationName = "Data import history";
    public const string SyncFoundationMigrationId = "010_SyncFoundation";
    public const string SyncFoundationMigrationName = "Sync foundation";
    public const string ItemEditPermissionMigrationId = "011_ItemEditPermissions";
    public const string ItemEditPermissionMigrationName = "Item edit permissions";
    public const string DailySalesRateMigrationId = "012_NullableDailySalesRate";
    public const string DailySalesRateMigrationName = "Nullable daily sales rate";
    public const string UserAdministrationMigrationId = "013_UserAdministration";
    public const string UserAdministrationMigrationName = "User administration";
    public const string StockMovementSourceMigrationId = "014_StockMovementSource";
    public const string StockMovementSourceMigrationName = "Stock movement source identity";
    public const string CustomerMasterMigrationId = "015_CustomerMaster";
    public const string CustomerMasterMigrationName = "Customer master";
    public const string SalesFoundationMigrationId = "016_SalesFoundation";
    public const string SalesFoundationMigrationName = "Sales foundation";
    public const string PosPaymentsMigrationId = "017_POSPaymentsAndCashSessions";
    public const string PosPaymentsMigrationName = "POS payments and cash sessions";
    public const string ManualPriceMigrationId = "018_ManualLinePriceOverride";
    public const string ManualPriceMigrationName = "Manual line price override";
    public const string ArabicSearchMigrationId = "019_ArabicSearchKeys";
    public const string ArabicSearchMigrationName = "Arabic search keys";
    public const string CustomerVerificationMigrationId = "020_CustomerVerificationAndSpecialPrices";
    public const string CustomerVerificationMigrationName = "Customer verification and special prices";
    public const string TwilioVerificationMigrationId = "021_TwilioPhoneVerification";
    public const string TwilioVerificationMigrationName = "Twilio phone verification";
    public const string RegistrationVerificationMigrationId = "022_RegistrationPhoneVerification";
    public const string RegistrationVerificationMigrationName = "Registration phone verification";
    public const string QuantitySpecialPriceMigrationId = "023_QuantitySpecialPrices";
    public const string QuantitySpecialPriceMigrationName = "Quantity special prices";
    public const string CreditPermissionMigrationId = "024_CreditPermissions";
    public const string CreditPermissionMigrationName = "Credit permissions";
    public const string CreditSaleOutboxMigrationId = "025_CreditSaleOutbox";
    public const string CreditSaleOutboxMigrationName = "Credit sale outbox";
    public const string CreditOutboxLeaseMigrationId = "026_CreditOutboxLease";
    public const string DebtCollectionMigrationId = "027_DebtCollections";
    public const string DebtCollectionMigrationName = "Debt collections";
    public const string CollectionReversalMigrationId = "028_CollectionReversals";
    public const string CollectionReversalMigrationName = "Collection reversals";
    public const string SupervisorCustomerManageMigrationId = "029_SupervisorCustomerManage";
    public const string SupervisorCustomerManageMigrationName = "Supervisor customer manage";
    public const string CustomerCreatePermissionMigrationId = "030_CustomerCreatePermission";
    public const string CustomerPasskeyMigrationId = "031_CustomerPasskeys";
    public const string CustomerPasskeyMigrationName = "Customer passkeys";
    public const string DeviceConfigurationMigrationId = "032_POSDeviceConfigurations";
    public const string DeviceConfigurationMigrationName = "POS device configurations";
    public const string CustomerPasskeyDraftMigrationId = "033_CustomerPasskeyDraft";
    public const string CustomerPasskeyDraftMigrationName = "Customer passkey draft";
    public const string CustomerReferenceMigrationId = "034_CustomerReferenceData";
    public const string CustomerReferenceMigrationName = "Customer reference data";
    public const string CustomerReferenceRetryMigrationId = "035_CustomerReferenceDataRetry";
    public const string CustomerReferenceRetryMigrationName = "Customer reference data retry";
    public const string CustomerMembershipExceptionMigrationId = "036_CustomerMembershipException";
    public const string CustomerMembershipExceptionMigrationName = "Customer membership exception";
    public const string BranchCreditPolicyMigrationId = "037_BranchCustomerCreditPolicies";
    public const string BranchCreditPolicyMigrationName = "Branch customer credit policies";
    public const string BranchFinancialInboxMigrationId = "038_BranchFinancialInbox";
    public const string BranchFinancialInboxMigrationName = "Branch financial inbox";
    public const string BranchOperationLogMigrationId = "039_BranchOperationLog";
    public const string BranchOperationLogMigrationName = "Branch operation log";
    public const string BranchCreditLedgerMigrationId = "040_BranchCreditLedger";
    public const string BranchCreditLedgerMigrationName = "Branch credit ledger";
    public const string OptionalCollectionSessionMigrationId = "041_OptionalCollectionSession";
    public const string OptionalCollectionSessionMigrationName = "Optional collection cash session";
    public const string CashboxMigrationId = "042_CashboxesAndSchemaHistory";
    public const string CashboxMigrationName = "Cashboxes and schema update history";
    public const string UnifiedSchemaMigrationId = "043_UnifiedSchemaObjects";
    public const string UnifiedSchemaMigrationName = "Unified schema objects";
    public const string UnifiedChecksMigrationId = "044_UnifiedSchemaChecks";
    public const string UnifiedChecksMigrationName = "Unified schema checks";
    public const string ItemPriceUniquenessMigrationId = "045_ItemPriceUniqueness";
    public const string ItemPriceUniquenessMigrationName = "Item price default and branch uniqueness";
    public const string SaleLineProfitMigrationId = "046_SaleLineProfit";
    public const string SaleLineProfitMigrationName = "Sale line unit and quantity profit";
    public const string CashDrawerMigrationId = "047_CashDrawer";
    public const string CashDrawerMigrationName = "Cash drawer counts and denominations";
    public const string CashDrawerOpenCountMigrationId = "048_CashDrawerOpenCount";
    public const string CashDrawerOpenCountMigrationName = "Allow another cash drawer count after the first";
    public const string DeviceSettingsSyncMigrationId = "049_PosDeviceSettingsSync";
    public const string DeviceSettingsSyncMigrationName = "POS device settings sync";
    public const string DeviceSettingsMirrorMigrationId = "050_PosDeviceSettingsMirror";
    public const string DeviceSettingsMirrorMigrationName = "POS initial values for every point";
    public const string EmployeeCashErrorActionsMigrationId = "051_EmployeeCashErrorActions";
    public const string EmployeeCashErrorActionsMigrationName = "Employee cash error offset, settlement and deferral";
    public const string CustomerStarThresholdsMigrationId = "052_CustomerStarThresholds";
    public const string CustomerStarThresholdsMigrationName = "Customer star thresholds";
    public const string QuickItemsMigrationId = "053_QuickItems";
    public const string QuickItemsMigrationName = "POS quick items";
    public const string InventoryCountingMigrationId = "054_InventoryCounting";
    public const string InventoryCountingMigrationName = "Inventory counting sessions and classification";
    public const string InventoryReviewMigrationId = "055_InventoryReview";
    public const string InventoryReviewMigrationName = "Inventory report, supervisor audit and quantity corrections";
    public const string InventoryCustomMigrationId = "056_InventoryCustom";
    public const string InventoryCustomMigrationName = "Custom inventories on the branch";
    // Owner decision, 24 November 2026: every stock movement goes to central at once; remote corrections by difference.
    public const string StockCentralRelayMigrationId = "057_StockCentralRelay";
    public const string StockCentralRelayMigrationName = "Stock movements relayed to central and corrections by difference";
    // Owner decision, 25 November 2026: central computes the sales rate, so the last 31 days of sales are sent once.
    public const string CentralSalesHistoryMigrationId = "058_CentralSalesHistory";
    public const string CentralSalesHistoryMigrationName = "Last 31 days of sales sent to central for the sales rate";
    // Owner decision, 27 November 2026: Shop1/Shop2 speeds stay and are not replaced by the daily job.
    public const string LegacySalesRateLockMigrationId = "059_LegacySalesRateLock";
    public const string LegacySalesRateLockMigrationName = "Lock item speeds copied from the original shop databases";
    public const string PurchaseInvoicesMigrationId = "060_PurchaseInvoices";
    public const string PurchaseInvoicesMigrationName = "Purchase invoices, company cost on approval and the central outbox";
    public const string PurchaseDocumentNumberMigrationId = "061_PurchaseDocumentNumber";
    public const string PurchaseDocumentNumberMigrationName = "Company-wide purchase invoice number reserved on the central database";
    public const string SupplierPaymentPermissionMigrationId = "062_SupplierPaymentPermission";
    public const string SupplierPaymentPermissionMigrationName = "Permission to reverse a supplier payment";
    // Same SQL file as central migration 052: attribute lists, item images, item audit columns, item permissions.
    public const string ItemCatalogDefinitionsMigrationId = "063_ItemCatalogDefinitions";
    public const string ItemCatalogDefinitionsMigrationName = "Item attribute lists, item images and item create permissions";
    // Arabic price type names (Price0 = السعر العادي) and the duplicate Retail type hidden. Same SQL file as central 053.
    public const string PriceTypeNamesMigrationId = "064_PriceTypeNames";
    public const string PriceTypeNamesMigrationName = "Arabic price type names and hidden duplicate Retail type";
    // Unregistered account scanned at the counter, kept for the seller to add or link. Same SQL file as central 054.
    public const string MembershipCounterPendingMigrationId = "065_MembershipCounterPending";
    public const string MembershipCounterPendingMigrationName = "Pending unregistered membership account at the counter";
    // Quantity is always known: unknown quantities become zero. Same SQL file as central 055.
    public const string QuantityAlwaysKnownMigrationId = "066_QuantityAlwaysKnown";
    public const string QuantityAlwaysKnownMigrationName = "Unknown stock quantities become zero";
    // Stock transfers between branches (quantity only). Same SQL file as central 056.
    public const string StockTransfersMigrationId = "067_StockTransfers";
    public const string StockTransfersMigrationName = "Stock transfers between branches";
    // Negative sale quantity returns the item inside the sale. Same SQL file as central 057.
    public const string SaleReturnLinesMigrationId = "068_SaleReturnLines";
    public const string SaleReturnLinesMigrationName = "Sale lines may have a negative quantity (return inside the sale)";
    // Cash transfers between POS points from the cash drawer screen. Same SQL file as central 058.
    public const string CashTransfersMigrationId = "069_CashTransfers";
    public const string CashTransfersMigrationName = "Cash transfers between POS points (send, receive, reject with return)";
    // Deferred amount on paper inside the cash drawer count. Same SQL file as central 059.
    public const string CashDrawerDeferredMigrationId = "070_CashDrawerDeferredAmount";
    public const string CashDrawerDeferredMigrationName = "Deferred amount on paper in the cash drawer count";
    // Card payments counted in the cash drawer as cash (option). Same SQL file as central 060.
    public const string CashDrawerCardMigrationId = "071_CashDrawerCardAmount";
    public const string CashDrawerCardMigrationName = "Card payments counted in the cash drawer as cash";
    // Operating expenses paid out of the cash drawer + destinations (central master data). Same SQL file as central 061.
    public const string CashExpensesMigrationId = "072_CashExpenses";
    public const string CashExpensesMigrationName = "Operating expenses paid out of the cash drawer";
    // Expected drawer amount may be negative (transfers/expenses). Same SQL file as central 062.
    public const string CashDrawerExpectedNegativeMigrationId = "073_CashDrawerExpectedNegative";
    public const string CashDrawerExpectedNegativeMigrationName = "Cash drawer expected amount may be negative";
    // Budgets (ميزانية) paid out of the cash drawer + destinations + manager audit. Same SQL file as central 063.
    public const string CashBudgetsMigrationId = "074_CashBudgets";
    public const string CashBudgetsMigrationName = "Budgets paid out of the cash drawer";
    public const string MembershipRoutingMigrationId = "075_MembershipRoutingRules";
    public const string MembershipRoutingMigrationName = "Membership verification routing rules";
    // «عكس النفقة»: negative reversal rows in CashExpenses (ReversalOfExpenseID). Same SQL file as central 069.
    public const string CashExpenseReversalsMigrationId = "076_CashExpenseReversals";
    public const string CashExpenseReversalsMigrationName = "Cash expense reversals";
    // «توجيه التحقق» log for the «التدقيق والمراجعة ← التحقق» report. Same SQL file as central 071.
    public const string MembershipRoutingEventsMigrationId = "077_MembershipRoutingEvents";
    public const string MembershipRoutingEventsMigrationName = "Membership verification routing log";
    // المشرف يضيف الصنف ويوقفه (Items.Create, Items.Deactivate). صفوف صلاحيات فقط.
    public const string SupervisorItemCreateMigrationId = "078_SupervisorItemCreate";
    public const string SupervisorItemCreateMigrationName = "Supervisor can add and deactivate items";
    // «عكس الحركة» للميزانيات: negative reversal rows in CashBudgets (ReversalOfBudgetID). Same SQL file as central 073.
    public const string CashBudgetReversalsMigrationId = "079_CashBudgetReversals";
    public const string CashBudgetReversalsMigrationName = "Cash budget reversals";
    // نوع جرد الجرار (استلام شيفت / إنهاء شيفت / دوري). Same SQL file as central 075.
    public const string CashDrawerCountTypeMigrationId = "080_CashDrawerCountType";
    public const string CashDrawerCountTypeMigrationName = "Cash drawer count type";
    // وجهة النفقة الثابتة «دفع تاجر»: دفعة التاجر النقدية تخرج من الجرار. Same SQL file as central 079.
    public const string SupplierCashPaymentsMigrationId = "081_SupplierCashPayments";
    public const string SupplierCashPaymentsMigrationName = "Supplier cash payments drawer destination";
    // «صلاحيات» لكل موظف: صلاحية «مشاهدة الأرباح» + جدول ما يخالف الدور لكل موظف. Same SQL file as central 080. Additive.
    public const string UserPermissionOverridesMigrationId = "082_UserPermissionOverrides";
    public const string UserPermissionOverridesMigrationName = "Per-employee permissions (view profit)";
    // «بطاقة العضوية في المحفظة»: مزوّد Wallet في حسابات العضوية + جدول تصميم البطاقة. Same SQL file as central 082. Additive.
    public const string MembershipWalletCardsMigrationId = "083_MembershipWalletCards";
    public const string MembershipWalletCardsMigrationName = "Membership wallet cards";
    // «أيقونة بطاقة العضوية»: صورتا الأيقونة ونسخته على جدول تصميم البطاقة. Same SQL file as central 083. Additive.
    public const string MembershipCardIconsMigrationId = "084_MembershipCardIcons";
    public const string MembershipCardIconsMigrationName = "Membership card icons";
    // «مرتجع للتاجر»: سطر بكمية سالبة في فاتورة الشراء مربوط بالفواتير التي دخل فيها الصنف. Same SQL file as central 086. Additive.
    public const string PurchaseReturnsMigrationId = "085_PurchaseReturns";
    public const string PurchaseReturnsMigrationName = "Purchase returns to the supplier (negative purchase lines linked to source invoices)";
    // «نقد ووصولات»: جزء الوصولات من كل تحويل مال وميزانية (المالك 20 ديسمبر 2026). Same SQL file as central 089. Additive.
    public const string CashReceiptsSplitMigrationId = "086_CashReceiptsSplit";
    public const string CashReceiptsSplitMigrationName = "Cash and receipts parts of money transfers and budgets";
    // «التكلفة قبل» في فاتورة الشراء: آخر تكلفة شراء للصنف بوحدة السطر (المالك 20 ديسمبر 2026). Same SQL file as central 090. Additive.
    public const string PurchasePreviousCostMigrationId = "087_PurchasePreviousCost";
    public const string PurchasePreviousCostMigrationName = "Previous purchase cost on purchase invoice lines";
    // وجهة النفقة الثابتة «سلفة على الراتب الشهري» (المالك 23 ديسمبر 2026). Same SQL file as central 091. One seed row.
    public const string SalaryAdvanceDestinationMigrationId = "088_SalaryAdvanceDestination";
    public const string SalaryAdvanceDestinationMigrationName = "Fixed salary advance expense destination";

    // «دوامي»: للجهاز الواحد بلا مركز. مع المركز تُستعمل جداول المركز وحدها. Same SQL file as central 092. New tables.
    public const string AttendanceMigrationId = "089_StaffAttendance";
    public const string AttendanceMigrationName = "Staff attendance (clock in and out)";
    // التحقق والاستراحات ورمز الدوام وإثبات الطلب. نفس الملف على المركز (094) والفرع (091). إضافي.
    public const string AttendanceChecksMigrationId = "091_StaffAttendanceChecks";
    public const string AttendanceChecksMigrationName = "Attendance breaks, optional punch checks, personal code and request evidence";
    // مجموعات الدوام وتاريخ سريان إعداداته. Same SQL file as central 093. Additive.
    public const string AttendancePoliciesMigrationId = "090_StaffAttendancePolicies";
    public const string AttendancePoliciesMigrationName = "Attendance groups and effective dates";
    // «طبيعة العمل»: راتب شهري أو أجر ساعة لكل موظف. Same SQL file as central 095. New table.
    public const string StaffPayMigrationId = "092_StaffPay";
    public const string StaffPayMigrationName = "Staff pay (monthly salary or hourly rate)";
    // «العروض والحزم» وما بيع منها. Same SQL file as central 096. New tables.
    public const string BundleOffersMigrationId = "093_BundleOffers";
    public const string BundleOffersMigrationName = "Bundle offers and offers sold per sale";
    // أرقام واتساب المربوطة بالزبون. Same SQL file as central 097. New table.
    public const string CustomerWhatsAppNumbersMigrationId = "094_CustomerWhatsAppNumbers";
    public const string CustomerWhatsAppNumbersMigrationName = "Customer WhatsApp numbers";
    // «سجل المهمات اليومية»: للجهاز الواحد بلا مركز. Same SQL file as central 099. New tables.
    public const string DailyTasksMigrationId = "095_DailyTasks";
    public const string DailyTasksMigrationName = "Daily tasks (templates, daily items, events)";
    // المرحلة الثانية: الصور والاعتماد والمهمة الطارئة. Same SQL file as central 100.
    public const string DailyTaskProofMigrationId = "096_DailyTaskProof";
    public const string DailyTaskProofMigrationName = "Daily task photos, review and exceptions";
    // المرحلة الثالثة: قرار المسؤول على ملخص الوردية. Same SQL file as central 101.
    public const string DailyTaskShiftsMigrationId = "097_DailyTaskShifts";
    public const string DailyTaskShiftsMigrationName = "Daily task shift summary review";
    // رفع ملف الإثبات على أجزاء. Same SQL file as central 102.
    public const string DailyTaskFilePartsMigrationId = "098_DailyTaskFileParts";
    public const string DailyTaskFilePartsMigrationName = "Daily task proof upload in parts";
    public const string PayrollMigrationId = "099_Payroll";
    public const string PayrollMigrationName = "Payroll slips, payments, advances and receipts";
    public const string PayrollPoliciesMigrationId = "100_PayrollPolicies";
    public const string PayrollPoliciesMigrationName = "Payroll absence and leave rules, legacy payroll archive";
    // تنبيه من يبيع ولم يسجل حضوره. نفس ملف المركز (108). Additive.
    public const string StaffPushMigrationId = "101_StaffPush";
    public const string StaffPushMigrationName = "Staff phone notifications and unregistered attendance sale notices";
    // سجل «طباعة الباركود». نفس ملف المركز (110). Additive.
    public const string LabelPrintJobsMigrationId = "102_LabelPrintJobs";
    public const string LabelPrintJobsMigrationName = "Barcode label print log";
    public const string CustomerCreatePermissionMigrationName = "Customer create permission";
    public const string CreditOutboxLeaseMigrationName = "Credit outbox lease";

    private static readonly string ApplicationVersion =
        typeof(MigrationRunner).Assembly.GetName().Version?.ToString(3) ?? "0.2.0";

    private readonly SemaphoreSlim _gate = new(1, 1);

    private static readonly IReadOnlyList<MigrationDefinition> Migrations =
    [
        new(
            InitialMigrationId,
            InitialMigrationName,
            "XtraPOS.Api.Data.Migrations.001_InitialSchema.sql"),
        new(
            UsersMigrationId,
            UsersMigrationName,
            "XtraPOS.Api.Data.Migrations.002_UsersRolesPermissions.sql"),
        new(
            RolesMigrationId,
            RolesMigrationName,
            "XtraPOS.Api.Data.Migrations.003_NormalizeSystemRoles.sql"),
        new(
            ItemsMigrationId,
            ItemsMigrationName,
            "XtraPOS.Api.Data.Migrations.004_ItemsInventoryFoundation.sql"),
        new(
            CatalogMigrationId,
            CatalogMigrationName,
            "XtraPOS.Api.Data.Migrations.005_CatalogModelRefinement.sql"),
        new(
            OwnershipMigrationId,
            OwnershipMigrationName,
            "XtraPOS.Api.Data.Migrations.006_InventoryOwnership.sql"),
        new(
            SkuQuantityMigrationId,
            SkuQuantityMigrationName,
            "XtraPOS.Api.Data.Migrations.007_RemoveSkuOnHandQuantity.sql"),
        new(
            ItemsViewMigrationId,
            ItemsViewMigrationName,
            "XtraPOS.Api.Data.Migrations.008_ItemsViewPermission.sql"),
        new(
            ImportHistoryMigrationId,
            ImportHistoryMigrationName,
            "XtraPOS.Api.Data.Migrations.009_DataImportHistory.sql"),
        new(
            SyncFoundationMigrationId,
            SyncFoundationMigrationName,
            "XtraPOS.Api.Data.Migrations.010_SyncFoundation.sql"),
        new(
            ItemEditPermissionMigrationId,
            ItemEditPermissionMigrationName,
            "XtraPOS.Api.Data.Migrations.011_ItemEditPermissions.sql"),
        new(
            DailySalesRateMigrationId,
            DailySalesRateMigrationName,
            "XtraPOS.Api.Data.Migrations.012_NullableDailySalesRate.sql"),
        new(
            UserAdministrationMigrationId,
            UserAdministrationMigrationName,
            "XtraPOS.Api.Data.Migrations.013_UserAdministration.sql"),
        new(
            StockMovementSourceMigrationId,
            StockMovementSourceMigrationName,
            "XtraPOS.Api.Data.Migrations.014_StockMovementSource.sql"),
        new(
            CustomerMasterMigrationId,
            CustomerMasterMigrationName,
            "XtraPOS.Api.Data.Migrations.015_CustomerMaster.sql"),
        new(
            SalesFoundationMigrationId,
            SalesFoundationMigrationName,
            "XtraPOS.Api.Data.Migrations.016_SalesFoundation.sql"),
        new(
            PosPaymentsMigrationId,
            PosPaymentsMigrationName,
            "XtraPOS.Api.Data.Migrations.017_POSPaymentsAndCashSessions.sql"),
        new(
            ManualPriceMigrationId,
            ManualPriceMigrationName,
            "XtraPOS.Api.Data.Migrations.018_ManualLinePriceOverride.sql"),
        new(
            ArabicSearchMigrationId,
            ArabicSearchMigrationName,
            "XtraPOS.Api.Data.Migrations.019_ArabicSearchKeys.sql"),
        new(
            CustomerVerificationMigrationId,
            CustomerVerificationMigrationName,
            "XtraPOS.Api.Data.Migrations.020_CustomerVerificationAndSpecialPrices.sql"),
        new(
            TwilioVerificationMigrationId,
            TwilioVerificationMigrationName,
            "XtraPOS.Api.Data.Migrations.021_TwilioPhoneVerification.sql"),
        new(
            RegistrationVerificationMigrationId,
            RegistrationVerificationMigrationName,
            "XtraPOS.Api.Data.Migrations.022_RegistrationPhoneVerification.sql"),
        new(
            QuantitySpecialPriceMigrationId,
            QuantitySpecialPriceMigrationName,
            "XtraPOS.Api.Data.Migrations.023_QuantitySpecialPrices.sql"),
        new(
            CreditPermissionMigrationId,
            CreditPermissionMigrationName,
            "XtraPOS.Api.Data.Migrations.024_CreditPermissions.sql"),
        new(
            CreditSaleOutboxMigrationId,
            CreditSaleOutboxMigrationName,
            "XtraPOS.Api.Data.Migrations.025_CreditSaleOutbox.sql"),
        new(
            CreditOutboxLeaseMigrationId,
            CreditOutboxLeaseMigrationName,
            "XtraPOS.Api.Data.Migrations.026_CreditOutboxLease.sql"),
        new(
            DebtCollectionMigrationId,
            DebtCollectionMigrationName,
            "XtraPOS.Api.Data.Migrations.027_DebtCollections.sql"),
        new(
            CollectionReversalMigrationId,
            CollectionReversalMigrationName,
            "XtraPOS.Api.Data.Migrations.028_CollectionReversals.sql"),
        new(
            SupervisorCustomerManageMigrationId,
            SupervisorCustomerManageMigrationName,
            "XtraPOS.Api.Data.Migrations.029_SupervisorCustomerManage.sql"),
        new(
            CustomerCreatePermissionMigrationId,
            CustomerCreatePermissionMigrationName,
            "XtraPOS.Api.Data.Migrations.030_CustomerCreatePermission.sql"),
        new(
            CustomerPasskeyMigrationId,
            CustomerPasskeyMigrationName,
            "XtraPOS.Api.Data.Migrations.031_CustomerPasskeys.sql"),
        new(
            DeviceConfigurationMigrationId,
            DeviceConfigurationMigrationName,
            "XtraPOS.Api.Data.Migrations.032_POSDeviceConfigurations.sql"),
        new(
            CustomerPasskeyDraftMigrationId,
            CustomerPasskeyDraftMigrationName,
            "XtraPOS.Api.Data.Migrations.033_CustomerPasskeyDraft.sql"),
        new(
            CustomerReferenceMigrationId,
            CustomerReferenceMigrationName,
            "XtraPOS.Api.Data.Migrations.034_CustomerReferenceData.sql"),
        new(
            CustomerReferenceRetryMigrationId,
            CustomerReferenceRetryMigrationName,
            "XtraPOS.Api.Data.Migrations.035_CustomerReferenceDataRetry.sql"),
        new(
            CustomerMembershipExceptionMigrationId,
            CustomerMembershipExceptionMigrationName,
            "XtraPOS.Api.Data.Migrations.036_CustomerMembershipException.sql"),
        new(
            BranchCreditPolicyMigrationId,
            BranchCreditPolicyMigrationName,
            "XtraPOS.Api.Data.Migrations.037_BranchCustomerCreditPolicies.sql"),
        new(
            BranchFinancialInboxMigrationId,
            BranchFinancialInboxMigrationName,
            "XtraPOS.Api.Data.Migrations.038_BranchFinancialInbox.sql"),
        new(
            BranchOperationLogMigrationId,
            BranchOperationLogMigrationName,
            "XtraPOS.Api.Data.Migrations.039_BranchOperationLog.sql"),
        new(
            BranchCreditLedgerMigrationId,
            BranchCreditLedgerMigrationName,
            "XtraPOS.Api.Data.Migrations.040_BranchCreditLedger.sql"),
        new(
            OptionalCollectionSessionMigrationId,
            OptionalCollectionSessionMigrationName,
            "XtraPOS.Api.Data.Migrations.041_OptionalCollectionSession.sql"),
        new(
            CashboxMigrationId,
            CashboxMigrationName,
            "XtraPOS.Api.Data.Migrations.042_CashboxesAndSchemaHistory.sql"),
        new(
            UnifiedSchemaMigrationId,
            UnifiedSchemaMigrationName,
            "XtraPOS.Api.Data.Migrations.043_UnifiedSchemaObjects.sql"),
        new(
            UnifiedChecksMigrationId,
            UnifiedChecksMigrationName,
            "XtraPOS.Api.Data.Migrations.044_UnifiedSchemaChecks.sql"),
        new(
            ItemPriceUniquenessMigrationId,
            ItemPriceUniquenessMigrationName,
            "XtraPOS.Api.Data.Migrations.045_ItemPriceUniqueness.sql"),
        new(
            SaleLineProfitMigrationId,
            SaleLineProfitMigrationName,
            "XtraPOS.Api.Data.Migrations.046_SaleLineProfit.sql"),
        new(
            CashDrawerMigrationId,
            CashDrawerMigrationName,
            "XtraPOS.Api.Data.Migrations.047_CashDrawer.sql"),
        new(
            CashDrawerOpenCountMigrationId,
            CashDrawerOpenCountMigrationName,
            "XtraPOS.Api.Data.Migrations.048_CashDrawerOpenCount.sql"),
        new(
            DeviceSettingsSyncMigrationId,
            DeviceSettingsSyncMigrationName,
            "XtraPOS.Api.Data.Migrations.049_PosDeviceSettingsSync.sql"),
        new(
            DeviceSettingsMirrorMigrationId,
            DeviceSettingsMirrorMigrationName,
            "XtraPOS.Api.Data.Migrations.050_PosDeviceSettingsMirror.sql"),
        new(
            EmployeeCashErrorActionsMigrationId,
            EmployeeCashErrorActionsMigrationName,
            "XtraPOS.Api.Data.Migrations.051_EmployeeCashErrorActions.sql"),
        new(
            CustomerStarThresholdsMigrationId,
            CustomerStarThresholdsMigrationName,
            "XtraPOS.Api.Data.Migrations.052_CustomerStarThresholds.sql"),
        new(
            QuickItemsMigrationId,
            QuickItemsMigrationName,
            "XtraPOS.Api.Data.Migrations.053_QuickItems.sql"),
        new(
            InventoryCountingMigrationId,
            InventoryCountingMigrationName,
            "XtraPOS.Api.Data.Migrations.054_InventoryCounting.sql"),
        new(
            InventoryReviewMigrationId,
            InventoryReviewMigrationName,
            "XtraPOS.Api.Data.Migrations.055_InventoryReview.sql"),
        new(
            InventoryCustomMigrationId,
            InventoryCustomMigrationName,
            "XtraPOS.Api.Data.Migrations.056_InventoryCustom.sql"),
        new(
            StockCentralRelayMigrationId,
            StockCentralRelayMigrationName,
            "XtraPOS.Api.Data.Migrations.057_StockCentralRelay.sql"),
        new(
            CentralSalesHistoryMigrationId,
            CentralSalesHistoryMigrationName,
            "XtraPOS.Api.Data.Migrations.058_CentralSalesHistory.sql"),
        new(
            LegacySalesRateLockMigrationId,
            LegacySalesRateLockMigrationName,
            "XtraPOS.Api.Data.Migrations.059_LegacySalesRateLock.sql"),
        new(
            PurchaseInvoicesMigrationId,
            PurchaseInvoicesMigrationName,
            "XtraPOS.Api.Data.Migrations.060_PurchaseInvoices.sql"),
        new(
            PurchaseDocumentNumberMigrationId,
            PurchaseDocumentNumberMigrationName,
            "XtraPOS.Api.Data.Migrations.061_PurchaseDocumentNumber.sql"),
        new(
            SupplierPaymentPermissionMigrationId,
            SupplierPaymentPermissionMigrationName,
            "XtraPOS.Api.Data.Migrations.062_SupplierPaymentPermission.sql"),
        new(
            ItemCatalogDefinitionsMigrationId,
            ItemCatalogDefinitionsMigrationName,
            "XtraPOS.Api.Data.Shared.ItemCatalogDefinitions.sql"),
        new(
            PriceTypeNamesMigrationId,
            PriceTypeNamesMigrationName,
            "XtraPOS.Api.Data.Shared.PriceTypeNames.sql"),
        new(
            MembershipCounterPendingMigrationId,
            MembershipCounterPendingMigrationName,
            "XtraPOS.Api.Data.Shared.MembershipCounterPending.sql"),
        new(
            QuantityAlwaysKnownMigrationId,
            QuantityAlwaysKnownMigrationName,
            "XtraPOS.Api.Data.Shared.QuantityAlwaysKnown.sql"),
        new(
            StockTransfersMigrationId,
            StockTransfersMigrationName,
            "XtraPOS.Api.Data.Shared.StockTransfers.sql"),
        new(
            SaleReturnLinesMigrationId,
            SaleReturnLinesMigrationName,
            "XtraPOS.Api.Data.Shared.SaleReturnLines.sql"),
        new(
            CashTransfersMigrationId,
            CashTransfersMigrationName,
            "XtraPOS.Api.Data.Shared.CashTransfers.sql"),
        new(
            CashDrawerDeferredMigrationId,
            CashDrawerDeferredMigrationName,
            "XtraPOS.Api.Data.Shared.CashDrawerDeferredAmount.sql"),
        new(
            CashDrawerCardMigrationId,
            CashDrawerCardMigrationName,
            "XtraPOS.Api.Data.Shared.CashDrawerCardAmount.sql"),
        new(
            CashExpensesMigrationId,
            CashExpensesMigrationName,
            "XtraPOS.Api.Data.Shared.CashExpenses.sql"),
        new(
            CashDrawerExpectedNegativeMigrationId,
            CashDrawerExpectedNegativeMigrationName,
            "XtraPOS.Api.Data.Shared.CashDrawerExpectedNegative.sql"),
        new(
            CashBudgetsMigrationId,
            CashBudgetsMigrationName,
            "XtraPOS.Api.Data.Shared.CashBudgets.sql"),
        new(
            MembershipRoutingMigrationId,
            MembershipRoutingMigrationName,
            "XtraPOS.Api.Data.Shared.MembershipRoutingRules.sql"),
        new(
            CashExpenseReversalsMigrationId,
            CashExpenseReversalsMigrationName,
            "XtraPOS.Api.Data.Shared.CashExpenseReversals.sql"),
        new(
            MembershipRoutingEventsMigrationId,
            MembershipRoutingEventsMigrationName,
            "XtraPOS.Api.Data.Shared.MembershipRoutingEvents.sql"),
        new(
            SupervisorItemCreateMigrationId,
            SupervisorItemCreateMigrationName,
            "XtraPOS.Api.Data.Shared.SupervisorItemCreate.sql"),
        new(
            CashBudgetReversalsMigrationId,
            CashBudgetReversalsMigrationName,
            "XtraPOS.Api.Data.Shared.CashBudgetReversals.sql"),
        new(
            CashDrawerCountTypeMigrationId,
            CashDrawerCountTypeMigrationName,
            "XtraPOS.Api.Data.Shared.CashDrawerCountType.sql"),
        new(
            SupplierCashPaymentsMigrationId,
            SupplierCashPaymentsMigrationName,
            "XtraPOS.Api.Data.Shared.SupplierCashPayments.sql"),
        new(
            UserPermissionOverridesMigrationId,
            UserPermissionOverridesMigrationName,
            "XtraPOS.Api.Data.Shared.UserPermissionOverrides.sql"),
        new(
            MembershipWalletCardsMigrationId,
            MembershipWalletCardsMigrationName,
            "XtraPOS.Api.Data.Shared.MembershipWalletCards.sql"),
        new(
            MembershipCardIconsMigrationId,
            MembershipCardIconsMigrationName,
            "XtraPOS.Api.Data.Shared.MembershipCardIcons.sql"),
        new(
            PurchaseReturnsMigrationId,
            PurchaseReturnsMigrationName,
            "XtraPOS.Api.Data.Shared.PurchaseReturns.sql"),
        new(
            CashReceiptsSplitMigrationId,
            CashReceiptsSplitMigrationName,
            "XtraPOS.Api.Data.Shared.CashReceiptsSplit.sql"),
        new(
            PurchasePreviousCostMigrationId,
            PurchasePreviousCostMigrationName,
            "XtraPOS.Api.Data.Shared.PurchasePreviousCost.sql"),
        new(
            SalaryAdvanceDestinationMigrationId,
            SalaryAdvanceDestinationMigrationName,
            "XtraPOS.Api.Data.Shared.SalaryAdvanceDestination.sql"),
        new(
            AttendanceMigrationId,
            AttendanceMigrationName,
            "XtraPOS.Api.Data.Shared.StaffAttendance.sql"),
        new(
            AttendancePoliciesMigrationId,
            AttendancePoliciesMigrationName,
            "XtraPOS.Api.Data.Shared.StaffAttendancePolicies.sql"),
        new(
            AttendanceChecksMigrationId,
            AttendanceChecksMigrationName,
            "XtraPOS.Api.Data.Shared.StaffAttendanceChecks.sql"),
        new(
            StaffPayMigrationId,
            StaffPayMigrationName,
            "XtraPOS.Api.Data.Shared.StaffPay.sql"),
        new(
            BundleOffersMigrationId,
            BundleOffersMigrationName,
            "XtraPOS.Api.Data.Shared.BundleOffers.sql"),
        new(
            CustomerWhatsAppNumbersMigrationId,
            CustomerWhatsAppNumbersMigrationName,
            "XtraPOS.Api.Data.Shared.CustomerWhatsAppNumbers.sql"),
        new(
            DailyTasksMigrationId,
            DailyTasksMigrationName,
            "XtraPOS.Api.Data.Shared.DailyTasks.sql"),
        new(
            DailyTaskProofMigrationId,
            DailyTaskProofMigrationName,
            "XtraPOS.Api.Data.Shared.DailyTaskProof.sql"),
        new(
            DailyTaskShiftsMigrationId,
            DailyTaskShiftsMigrationName,
            "XtraPOS.Api.Data.Shared.DailyTaskShifts.sql"),
        new(
            DailyTaskFilePartsMigrationId,
            DailyTaskFilePartsMigrationName,
            "XtraPOS.Api.Data.Shared.DailyTaskFileParts.sql"),
        new(
            PayrollMigrationId,
            PayrollMigrationName,
            "XtraPOS.Api.Data.Shared.Payroll.sql"),
        new(
            PayrollPoliciesMigrationId,
            PayrollPoliciesMigrationName,
            "XtraPOS.Api.Data.Shared.PayrollPolicies.sql"),
        new(
            StaffPushMigrationId,
            StaffPushMigrationName,
            "XtraPOS.Api.Data.Shared.StaffPush.sql"),
        new(
            LabelPrintJobsMigrationId,
            LabelPrintJobsMigrationName,
            "XtraPOS.Api.Data.Shared.LabelPrintJobs.sql"),
    ];

    public async Task ApplyPendingAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await ApplyPendingCoreAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<string>> ListPendingAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connections.CreateBranchConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var exists = new SqlCommand("SELECT OBJECT_ID(N'dbo.DatabaseSchemaHistory', N'U');", connection);
        var objectId = await exists.ExecuteScalarAsync(cancellationToken);
        var applied = new HashSet<string>(StringComparer.Ordinal);
        if (objectId is not null and not DBNull)
        {
            await using var command = new SqlCommand("SELECT MigrationID FROM dbo.DatabaseSchemaHistory;", connection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                applied.Add(reader.GetString(0));
            }
        }

        return Migrations.Select(migration => migration.Id).Where(id => !applied.Contains(id)).ToArray();
    }

    public async Task<SchemaInspection> InspectAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connections.CreateBranchConnectionString());
        await connection.OpenAsync(cancellationToken);

        var collation = await ReadCollationAsync(connection, cancellationToken);
        var tables = await ReadTablesAsync(connection, cancellationToken);
        var migrations = await ReadMigrationIdsAsync(connection, cancellationToken);
        var conflictingCollations = await CountConflictingCollationsAsync(connection, cancellationToken);

        return new SchemaInspection(collation, tables, migrations, conflictingCollations);
    }

    public async Task ApplyPendingToAsync(string connectionString, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
            var applied = await ReadAppliedIdsAsync(connection, transaction, cancellationToken);
            foreach (var migration in Migrations)
            {
                if (applied.Contains(migration.Id))
                {
                    continue;
                }

                var sql = ReadEmbeddedSql(migration.ResourceName);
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
        finally
        {
            _gate.Release();
        }
    }

    private async Task ApplyPendingCoreAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connections.CreateBranchConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);

        var applied = await ReadAppliedIdsAsync(connection, transaction, cancellationToken);
        foreach (var migration in Migrations)
        {
            if (applied.Contains(migration.Id))
            {
                logger.LogInformation("Migration {MigrationId} is already applied.", migration.Id);
                continue;
            }

            var sql = ReadEmbeddedSql(migration.ResourceName);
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
            logger.LogInformation("Applied migration {MigrationId}.", migration.Id);
        }

        await transaction.CommitAsync(cancellationToken);
        await ArabicSearchKeyBackfill.ApplyAsync(connection, cancellationToken);
    }

    private static async Task<HashSet<string>> ReadAppliedIdsAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var exists = new SqlCommand(
            "SELECT OBJECT_ID(N'dbo.DatabaseSchemaHistory', N'U');",
            connection,
            transaction);
        var objectId = await exists.ExecuteScalarAsync(cancellationToken);
        if (objectId is null or DBNull)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        var applied = new HashSet<string>(StringComparer.Ordinal);
        await using var command = new SqlCommand(
            "SELECT MigrationID FROM dbo.DatabaseSchemaHistory WITH (UPDLOCK, HOLDLOCK);",
            connection,
            transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            applied.Add(reader.GetString(0));
        }

        return applied;
    }

    private static async Task<string?> ReadCollationAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT DATABASEPROPERTYEX(DB_NAME(), 'Collation');", connection);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is string collation ? collation : null;
    }

    private static async Task<HashSet<string>> ReadTablesAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var command = new SqlCommand(
            "SELECT name FROM sys.tables WHERE schema_id = SCHEMA_ID(N'dbo');",
            connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            tables.Add(reader.GetString(0));
        }

        return tables;
    }

    private static async Task<HashSet<string>> ReadMigrationIdsAsync(
        SqlConnection connection,
        CancellationToken cancellationToken)
    {
        var migrations = new HashSet<string>(StringComparer.Ordinal);
        await using var exists = new SqlCommand(
            "SELECT OBJECT_ID(N'dbo.DatabaseSchemaHistory', N'U');",
            connection);
        var objectId = await exists.ExecuteScalarAsync(cancellationToken);
        if (objectId is null or DBNull)
        {
            return migrations;
        }

        await using var command = new SqlCommand(
            "SELECT MigrationID FROM dbo.DatabaseSchemaHistory;",
            connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            migrations.Add(reader.GetString(0));
        }

        return migrations;
    }

    private static async Task<int> CountConflictingCollationsAsync(
        SqlConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT COUNT(*)
            FROM sys.columns AS c
            INNER JOIN sys.tables AS t ON t.object_id = c.object_id
            WHERE t.schema_id = SCHEMA_ID(N'dbo')
              AND c.collation_name IS NOT NULL
              AND c.collation_name <> N'Arabic_CI_AS';
            """,
            connection);
        return (int)(await command.ExecuteScalarAsync(cancellationToken) ?? 0);
    }

    private static string ReadEmbeddedSql(string resourceName)
    {
        var assembly = typeof(MigrationRunner).Assembly;
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing migration resource {resourceName}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

public sealed record MigrationDefinition(string Id, string Name, string ResourceName);

public sealed class SchemaInspection(
    string? Collation,
    IReadOnlySet<string> Tables,
    IReadOnlySet<string> AppliedMigrationIds,
    int ConflictingCollationCount)
{
    private static readonly string[] RequiredTables =
    [
        "Businesses",
        "Branches",
        "POSStations",
        "Devices",
        "DatabaseSchemaHistory",
        "SystemSettings",
        "Users",
        "Roles",
        "Permissions",
        "UserRoles",
        "RolePermissions",
        "UserBranchAccess",
        "UserLoginAudit",
        "Items",
        "ItemUnits",
        "PriceTypes",
        "ItemPrices",
        "ItemPriceHistory",
        "ItemBranchInventory",
        "BranchStockBalances",
        "StockMovementTypes",
        "StockMovements",
        "DataImportHistory",
        "SyncEndpoints",
        "SyncCheckpoints",
        "SyncInbox",
        "SyncOutbox",
        "CustomerClassifications",
        "Customers",
        "CustomerAdministrationAudit",
        "Sales",
        "SaleItems",
        "POSCashSessions",
        "SalePayments",
        "Cashboxes",
        "SchemaUpdateHistory",
        "CashDenominations",
        "CashDrawerCounts",
        "CashDrawerCountLines",
        "EmployeeCashErrors",
        "CashDrawerDecisions",
    ];

    public bool IsValid { get; } =
        string.Equals(Collation, BranchDatabase.Collation, StringComparison.Ordinal)
        && ConflictingCollationCount == 0
        && AppliedMigrationIds.Contains(MigrationRunner.InitialMigrationId)
        && AppliedMigrationIds.Contains(MigrationRunner.UsersMigrationId)
        && AppliedMigrationIds.Contains(MigrationRunner.RolesMigrationId)
        && AppliedMigrationIds.Contains(MigrationRunner.ItemsMigrationId)
        && AppliedMigrationIds.Contains(MigrationRunner.CatalogMigrationId)
        && AppliedMigrationIds.Contains(MigrationRunner.OwnershipMigrationId)
        && AppliedMigrationIds.Contains(MigrationRunner.SkuQuantityMigrationId)
        && AppliedMigrationIds.Contains(MigrationRunner.ItemsViewMigrationId)
        && AppliedMigrationIds.Contains(MigrationRunner.ImportHistoryMigrationId)
        && AppliedMigrationIds.Contains(MigrationRunner.SyncFoundationMigrationId)
        && AppliedMigrationIds.Contains(MigrationRunner.ItemEditPermissionMigrationId)
        && AppliedMigrationIds.Contains(MigrationRunner.DailySalesRateMigrationId)
        && AppliedMigrationIds.Contains(MigrationRunner.UserAdministrationMigrationId)
        && AppliedMigrationIds.Contains(MigrationRunner.StockMovementSourceMigrationId)
        && AppliedMigrationIds.Contains(MigrationRunner.CustomerMasterMigrationId)
        && AppliedMigrationIds.Contains(MigrationRunner.SalesFoundationMigrationId)
        && AppliedMigrationIds.Contains(MigrationRunner.PosPaymentsMigrationId)
        && AppliedMigrationIds.Contains(MigrationRunner.ManualPriceMigrationId)
        && AppliedMigrationIds.Contains(MigrationRunner.ArabicSearchMigrationId)
        && RequiredTables.All(Tables.Contains);

    public string Diagnostic =>
        $"Collation={Collation ?? "(none)"}; ConflictingCollations={ConflictingCollationCount}; Migrations={string.Join(",", AppliedMigrationIds)}; Tables={string.Join(",", Tables)}";
}
