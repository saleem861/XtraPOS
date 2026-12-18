import { useEffect, useLayoutEffect, useMemo, useState } from "react";
import { createPortal } from "react-dom";
import { ArrowLeftRight, PencilLine, Sparkles, ClipboardCheck, ClipboardList, Coins, KeyRound, Link2, Monitor, Package, ReceiptText, RotateCcw, ScrollText, Settings, ShieldCheck, ShoppingCart, Star, TrendingUp, Truck, TriangleAlert, UserCheck, UserRound, Users, UsersRound, Wallet, WalletCards, Landmark, MapPin, HandCoins } from "lucide-react";
import { deviceHeaders } from "../api/client";
import { createItemCreateClient } from "../api/itemCreate";
import { createItemClient } from "../api/items";
import { getLicenseGate, refreshLicenseGate, type LicenseGate } from "../api/license";
import { clearFollowerDevice, releaseFollowerDevice } from "../api/centralHost";
import { clearPersistedDevice } from "../storage/deviceConfig";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { AiAssistantScreen } from "./AiAssistantScreen";
import { CustomersMenuScreen } from "./CustomersMenuScreen";
import { ScreenHeader } from "./ScreenHeader";
import { CentralSetupScreen } from "./CentralSetupScreen";
import { ItemCatalogScreen } from "./ItemCatalogScreen";
import { ItemCreateScreen } from "./ItemCreateScreen";
import { ItemsMenuScreen } from "./ItemsMenuScreen";
import { PosScreen } from "./PosScreen";
import { OperationLogScreen } from "./OperationLogScreen";
import { UserManagementScreen } from "./UserManagementScreen";
import { CashDenominationScreen } from "./CashDenominationScreen";
import { CashDrawerReviewScreen } from "./CashDrawerReviewScreen";
import { DeviceInitialValuesScreen } from "./DeviceInitialValuesScreen";
import { DeviceRenameScreen } from "./DeviceRenameScreen";
import { EmployeeCashErrorsScreen } from "./EmployeeCashErrorsScreen";
import { CashExpensesReviewScreen } from "./CashExpensesReviewScreen";
import { CashBudgetsReviewScreen } from "./CashBudgetsReviewScreen";
import { CashDrawerMovementsScreen } from "./CashDrawerMovementsScreen";
import { SalesInquiryScreen } from "./SalesInquiryScreen";
import { ProfitLossScreen } from "./ProfitLossScreen";
import { FixedCostsScreen } from "./FixedCostsScreen";
import { BranchLocationsScreen } from "./BranchLocationsScreen";
import { MoneyPointsScreen } from "./MoneyPointsScreen";
import { CustomerStarsSettingsScreen } from "./CustomerStarsSettingsScreen";
import { MembershipRoutingAuditScreen } from "./MembershipRoutingAuditScreen";
import { MembershipRoutingSettingsScreen } from "./MembershipRoutingSettingsScreen";
import { MembershipCardDesignScreen } from "./MembershipCardDesignScreen";
import { QuickItemsSettingsScreen } from "./QuickItemsSettingsScreen";
import { LicenseScreen } from "./LicenseScreen";
import { PurchasesScreen } from "./PurchasesScreen";
import { TransfersScreen } from "./TransfersScreen";

interface HomeScreenProps {
  session: DeviceSession;
  user: CurrentUser;
  pending: boolean;
  onLogout: () => void;
  onReset: (freshSetup: boolean) => void;
  /** الموبايل (الجهاز التابع): بطاقة «الجرد» أولاً، تفتح تطبيق الجرد المصمم للموبايل. */
  onInventory?: () => void;
}

export function HomeScreen({ session, user, pending, onLogout, onReset, onInventory }: HomeScreenProps) {
  const [showItems, setShowItems] = useState(false);
  const [showCatalog, setShowCatalog] = useState(false);
  const [showAddItem, setShowAddItem] = useState(false);
  const [showPos, setShowPos] = useState(false);
  const [showSettings, setShowSettings] = useState(false);
  const [showUsers, setShowUsers] = useState(false);
  const [showCentral, setShowCentral] = useState(false);
  const [showCustomers, setShowCustomers] = useState(false);
  const [showOperationLog, setShowOperationLog] = useState(false);
  const [showDenominations, setShowDenominations] = useState(false);
  const [showDrawerReview, setShowDrawerReview] = useState(false);
  const [showDeviceSettings, setShowDeviceSettings] = useState(false);
  const [showRename, setShowRename] = useState(false);
  const [showLocations, setShowLocations] = useState(false);
  const [showMoneyPoints, setShowMoneyPoints] = useState(false);
  // الاسم بعد «إعادة تسمية الجهاز» (يظهر في رأس الإعدادات دون إعادة الدخول).
  const [renamedTo, setRenamedTo] = useState<string | null>(null);
  const [showAudit, setShowAudit] = useState(false);
  const [showSales, setShowSales] = useState(false);
  const [showErrors, setShowErrors] = useState(false);
  const [showExpenses, setShowExpenses] = useState(false);
  const [showBudgets, setShowBudgets] = useState(false);
  const [showDrawerMoves, setShowDrawerMoves] = useState(false);
  const [showRoutingAudit, setShowRoutingAudit] = useState(false);
  const [showProfitLoss, setShowProfitLoss] = useState(false);
  const [showFixedCosts, setShowFixedCosts] = useState(false);
  const [showStars, setShowStars] = useState(false);
  const [showRouting, setShowRouting] = useState(false);
  const [showCardDesign, setShowCardDesign] = useState(false);
  const [showQuickItems, setShowQuickItems] = useState(false);
  const [showLicense, setShowLicense] = useState(false);
  const [showPurchases, setShowPurchases] = useState(false);
  const [showTransfers, setShowTransfers] = useState(false);
  const [showAi, setShowAi] = useState(false);
  const [resetOpen, setResetOpen] = useState(false);
  const [licenseGate, setLicenseGate] = useState<LicenseGate | null>(null);
  const [licenseChecking, setLicenseChecking] = useState(false);
  const [deleteDatabase, setDeleteDatabase] = useState(false);
  const [resetError, setResetError] = useState("");
  const client = useMemo(() => createItemClient(session), [session]);
  const formClient = useMemo(() => createItemCreateClient(session), [session]);
  const roleNames = user.roles.map((role) => role.roleName).join("، ");
  const isAdmin = user.permissions.includes("System.Administer");
  const canViewItems = isAdmin || user.permissions.includes("Items.View");
  const canViewUsers = isAdmin || user.permissions.includes("Users.View");
  const canReviewDrawer = isAdmin || user.permissions.includes("CashDrawer.Review") || user.roles.some((role) => role.roleCode === "Supervisor" || role.roleCode === "Admin");
  const canConfigureDrawer = isAdmin || user.permissions.includes("CashDrawer.Configure") || user.roles.some((role) => role.roleCode === "Supervisor" || role.roleCode === "Admin");
  const canCreateItems = isAdmin || user.permissions.includes("Items.Create");
  const canDeactivateItems = isAdmin || user.permissions.includes("Items.Deactivate");
  const canManageItemLists = isAdmin || user.permissions.includes("Items.Create") || user.permissions.includes("Items.ManageLists");
  const canManageQuickItems = isAdmin
    || user.permissions.includes("Items.EditMaster")
    || user.permissions.includes("Items.EditBranchState")
    || user.roles.some((role) => role.roleCode === "Supervisor" || role.roleCode === "Admin" || role.roleCode === "Manager");
  const canManageStars = isAdmin || user.permissions.includes("Customers.Manage");
  // تقرير الربح والخسارة والتكاليف الثابتة: من يملك «مشاهدة الأرباح» (افتراضياً المدير والمشرف، وتُغيَّر لكل موظف من «صلاحيات»).
  const canSeeProfit = isAdmin || user.permissions.includes("Sales.ViewProfit");
  const canManagePurchases = isAdmin || user.permissions.includes("Purchases.Manage");
  const canReversePayment = isAdmin || user.permissions.includes("Purchases.ReversePayment");
  const canManageTransfers = isAdmin || user.permissions.includes("Transfers.Manage");
  // «الذكاء الاصطناعي»: للمدير فقط (مدير النظام أو دور «مدير»).
  const isManager = isAdmin || user.roles.some((role) => role.roleCode === "Admin" || role.roleCode === "Manager" || role.roleName === "مدير" || role.roleName === "مدير النظام");
  const canConfigureDevice = isAdmin || user.permissions.includes("Devices.ConfigureCurrent") || user.roles.some((role) => role.roleCode === "Supervisor" || role.roleCode === "Admin");

  useEffect(() => {
    const home = () => {
      setShowItems(false);
      setShowCatalog(false);
      setShowAddItem(false);
      setShowPos(false);
      setShowSettings(false);
      setShowUsers(false);
      setShowCentral(false);
      setShowCustomers(false);
      setShowOperationLog(false);
      setShowDenominations(false);
      setShowDrawerReview(false);
      setShowDeviceSettings(false);
      setShowRename(false);
      setShowLocations(false);
      setShowAudit(false);
      setShowSales(false);
      setShowErrors(false);
      setShowExpenses(false);
      setShowBudgets(false);
      setShowDrawerMoves(false);
      setShowStars(false);
      setShowRouting(false);
      setShowCardDesign(false);
      setShowQuickItems(false);
      setShowLicense(false);
      setShowPurchases(false);
      setShowTransfers(false);
      setShowAi(false);
      setResetOpen(false);
    };
    window.addEventListener("xtrapos-home", home);
    return () => window.removeEventListener("xtrapos-home", home);
  }, []);

  // بوابة الترخيص: تُقرأ عند الفتح وبعد الرجوع من «ترخيص VellPOS» (التفعيل أو إعادة الفحص).
  useEffect(() => {
    if (showLicense) return;
    let active = true;
    void getLicenseGate().then((gate) => {
      if (active) setLicenseGate(gate);
    });
    return () => {
      active = false;
    };
  }, [showLicense]);

  async function resetDevice() {
    setResetError("");
    if (session.follower) {
      // النقطة التابعة (طلب المالك 14 ديسمبر 2026): يُلغى ربطها في المركز ويُحرَّر رقمها، ثم تعود لشاشة الإعداد.
      try {
        await releaseFollowerDevice(session);
      } catch (error) {
        setResetError(error instanceof Error && error.message ? error.message : "تعذر إعادة تهيئة هذه النقطة.");
        return;
      }
      clearFollowerDevice();
      onReset(true);
      return;
    }
    const response = await fetch("/api/device/reset", {
      method: "POST",
      headers: { ...deviceHeaders(session), "Content-Type": "application/json" },
      body: JSON.stringify({
        deregisterCentral: true,
        deleteExclusiveDatabase: deleteDatabase,
        exclusiveLocal: false,
        backupVerified: false,
        unsyncedFinancial: false,
        databaseName: "",
      }),
    });
    const payload = await response.json().catch(() => null) as { message?: string; databaseDeleted?: boolean } | null;
    if (!response.ok) {
      setResetError(payload?.message?.trim() || "تعذر إعادة تهيئة هذا الجهاز.");
      return;
    }
    await clearPersistedDevice();
    onReset(payload?.databaseDeleted === true);
  }

  if (licenseGate?.blocked && !(showLicense && isAdmin)) {
    return (
      <section className="card settings-screen license-blocked" role="alert">
        <ScreenHeader title="ترخيص VellPOS" context={licenseGate.companyName ?? session.businessName} />
        <p className="form-error">{licenseGate.message || "هذا الحاسوب غير مفعّل بترخيص VellPOS."}</p>
        <button
          className="ghost-button"
          type="button"
          disabled={pending || licenseChecking}
          onClick={() => {
            setLicenseChecking(true);
            void refreshLicenseGate().then((gate) => {
              setLicenseChecking(false);
              if (gate) setLicenseGate(gate);
            });
          }}
        >
          {licenseChecking ? "جاري الفحص…" : "إعادة الفحص"}
        </button>
        {isAdmin ? (
          <button className="primary-button" type="button" disabled={pending} onClick={() => setShowLicense(true)}>
            ترخيص VellPOS
          </button>
        ) : (
          <p className="form-notice">اطلب من مدير النظام تفعيل الترخيص أو تجديده.</p>
        )}
        <button className="ghost-button" type="button" disabled={pending} onClick={onLogout}>تسجيل الخروج</button>
      </section>
    );
  }

  if (showPos && canViewItems) {
    return <PosScreen session={session} user={user} onBack={() => setShowPos(false)} onLogout={onLogout} />;
  }

  if (showAi && isManager) {
    return <AiAssistantScreen session={session} onBack={() => setShowAi(false)} />;
  }

  if (showPurchases && canManagePurchases) {
    return <PurchasesScreen session={session} userName={user.displayName} canReversePayment={canReversePayment} onBack={() => setShowPurchases(false)} />;
  }

  if (showTransfers && canManageTransfers) {
    return <TransfersScreen session={session} userName={user.displayName} onBack={() => setShowTransfers(false)} />;
  }

  if (showItems && showQuickItems && canManageQuickItems) {
    return <QuickItemsSettingsScreen session={session} onBack={() => setShowQuickItems(false)} />;
  }

  if (showItems && showAddItem && canCreateItems) {
    return <ItemCreateScreen session={session} canManageLists={canManageItemLists} onBack={() => setShowAddItem(false)} />;
  }

  if (showItems && showCatalog && canViewItems) {
    return <ItemCatalogScreen client={client} formClient={formClient} canManageLists={canManageItemLists} canDeactivate={canDeactivateItems} onHome={() => setShowCatalog(false)} />;
  }

  if (showItems && canViewItems) {
    return (
      <ItemsMenuScreen
        onBack={() => setShowItems(false)}
        onBrowse={() => setShowCatalog(true)}
        onAddItem={canCreateItems ? () => setShowAddItem(true) : undefined}
        onQuickItems={canManageQuickItems ? () => setShowQuickItems(true) : undefined}
      />
    );
  }

  if (showUsers && canViewUsers) {
    return (
      <UserManagementScreen
        session={session}
        onHome={() => {
          setShowUsers(false);
          setShowSettings(false);
        }}
        onBack={() => setShowUsers(false)}
      />
    );
  }

  if (showLicense && isAdmin) {
    return <LicenseScreen session={session} onBack={() => setShowLicense(false)} />;
  }

  if (showCentral && isAdmin) {
    return <CentralSetupScreen session={session} onHome={() => setShowCentral(false)} />;
  }

  if (showCustomers) {
    return <CustomersMenuScreen session={session} user={user} onBack={() => setShowCustomers(false)} />;
  }

  if (showOperationLog) {
    return <OperationLogScreen session={session} onBack={() => setShowOperationLog(false)} />;
  }

  if (showDenominations && canConfigureDrawer) {
    return <CashDenominationScreen session={session} onBack={() => setShowDenominations(false)} />;
  }

  if (showDrawerReview && canReviewDrawer) {
    return <CashDrawerReviewScreen session={session} onBack={() => setShowDrawerReview(false)} />;
  }

  if (showSales && canReviewDrawer) {
    return <SalesInquiryScreen session={session} onBack={() => setShowSales(false)} />;
  }

  if (showRoutingAudit && canReviewDrawer) {
    return <MembershipRoutingAuditScreen session={session} onBack={() => setShowRoutingAudit(false)} />;
  }

  if (showDrawerMoves && canReviewDrawer) {
    return <CashDrawerMovementsScreen session={session} user={user} onBack={() => setShowDrawerMoves(false)} />;
  }

  if (showBudgets && canReviewDrawer) {
    return <CashBudgetsReviewScreen session={session} user={user} onBack={() => setShowBudgets(false)} />;
  }

  if (showExpenses && canReviewDrawer) {
    return <CashExpensesReviewScreen session={session} user={user} onBack={() => setShowExpenses(false)} />;
  }

  if (showErrors && canReviewDrawer) {
    return <EmployeeCashErrorsScreen session={session} user={user} onBack={() => setShowErrors(false)} />;
  }

  if (showFixedCosts && canSeeProfit) {
    return <FixedCostsScreen session={session} onBack={() => setShowFixedCosts(false)} />;
  }

  if (showProfitLoss && canSeeProfit) {
    return <ProfitLossScreen session={session} onBack={() => setShowProfitLoss(false)} onFixedCosts={() => setShowFixedCosts(true)} />;
  }

  // «التدقيق والمراجعة»: للمشرف والمدير.
  if (showAudit && canReviewDrawer) {
    return (
      <section className="card settings-screen">
        <ScreenHeader
          title="التدقيق والمراجعة"
          context={`${user.branchName} · ${user.stationName} · ${user.deviceName}`}
          onBack={() => setShowAudit(false)}
        />
        <div className="home-nav">
          <button className="home-nav-card" type="button" onClick={() => setShowSales(true)}>
            <span className="home-nav-icon" aria-hidden="true"><ReceiptText /></span>
            <span>
              <strong>المبيعات</strong>
              <small>مراجعة المبيعات وتصديرها</small>
            </span>
          </button>
          <button className="home-nav-card" type="button" onClick={() => setShowErrors(true)}>
            <span className="home-nav-icon" aria-hidden="true"><TriangleAlert /></span>
            <span>
              <strong>الأخطاء</strong>
              <small>أخطاء الموظفين بالجرار وتسويتها</small>
            </span>
          </button>
          <button className="home-nav-card" type="button" onClick={() => setShowDrawerReview(true)}>
            <span className="home-nav-icon" aria-hidden="true"><ClipboardList /></span>
            <span>
              <strong>مراجعة الجرد</strong>
              <small>عمليات جرار كل الفروع</small>
            </span>
          </button>
          <button className="home-nav-card" type="button" onClick={() => setShowExpenses(true)}>
            <span className="home-nav-icon" aria-hidden="true"><Wallet /></span>
            <span>
              <strong>النفقات</strong>
              <small>تدقيق النفقات وعكسها</small>
            </span>
          </button>
          <button className="home-nav-card" type="button" onClick={() => setShowBudgets(true)}>
            <span className="home-nav-icon" aria-hidden="true"><Landmark /></span>
            <span>
              <strong>الميزانيات</strong>
              <small>تدقيق الميزانيات وعكس الحركة</small>
            </span>
          </button>
          <button className="home-nav-card" type="button" onClick={() => setShowDrawerMoves(true)}>
            <span className="home-nav-icon" aria-hidden="true"><ArrowLeftRight /></span>
            <span>
              <strong>حركات الجرار</strong>
              <small>التحويلات والنفقات والميزانيات لنقطة</small>
            </span>
          </button>
          <button className="home-nav-card" type="button" onClick={() => setShowRoutingAudit(true)}>
            <span className="home-nav-icon" aria-hidden="true"><UserCheck /></span>
            <span>
              <strong>التحقق</strong>
              <small>من ظهرت له شاشة التحقق ونتيجتها</small>
            </span>
          </button>
          {canSeeProfit ? (
            <button className="home-nav-card" type="button" onClick={() => setShowProfitLoss(true)}>
              <span className="home-nav-icon" aria-hidden="true"><TrendingUp /></span>
              <span>
                <strong>تقرير الربح والخسارة</strong>
                <small>النتيجة وسببها والتوصية</small>
              </span>
            </button>
          ) : null}
          {canSeeProfit ? (
            <button className="home-nav-card" type="button" onClick={() => setShowFixedCosts(true)}>
              <span className="home-nav-icon" aria-hidden="true"><Wallet /></span>
              <span>
                <strong>التكاليف الثابتة</strong>
                <small>المعطيات المالية: إيجار، اتصالات، ضريبة</small>
              </span>
            </button>
          ) : null}
        </div>
      </section>
    );
  }

  if (showCardDesign && canManageStars) {
    return <MembershipCardDesignScreen session={session} onBack={() => setShowCardDesign(false)} />;
  }

  if (showRouting && canManageStars) {
    return <MembershipRoutingSettingsScreen session={session} onBack={() => setShowRouting(false)} />;
  }

  if (showStars && canManageStars) {
    return <CustomerStarsSettingsScreen session={session} onBack={() => setShowStars(false)} />;
  }

  if (showDeviceSettings && canConfigureDevice) {
    return <DeviceInitialValuesScreen session={session} user={user} onBack={() => setShowDeviceSettings(false)} />;
  }

  // جهاز تابع/موبايل: اسم المحطة هو اسم الجهاز. حاسوب الفرع: اسم محطته (كاونتر 1…).
  const deviceTitle = renamedTo ?? (user.stationName || user.deviceName);
  const settingsContext = renamedTo
    ? `${user.branchName} · ${renamedTo}`
    : `${user.branchName} · ${user.stationName} · ${user.deviceName}`;

  if (showRename && canConfigureDevice) {
    return (
      <DeviceRenameScreen
        session={session}
        currentName={deviceTitle}
        context={settingsContext}
        onRenamed={setRenamedTo}
        onBack={() => setShowRename(false)}
      />
    );
  }

  if (showLocations && canConfigureDevice) {
    return <BranchLocationsScreen session={session} context={settingsContext} onBack={() => setShowLocations(false)} />;
  }

  if (showMoneyPoints && canConfigureDrawer) {
    return <MoneyPointsScreen session={session} context={settingsContext} onBack={() => setShowMoneyPoints(false)} />;
  }

  if (showSettings) {
    return (
      <section className="card settings-screen">
        <ScreenHeader
          title="الإعدادات"
          context={settingsContext}
          onBack={() => {
            setResetOpen(false);
            setShowSettings(false);
          }}
        />
        {resetOpen ? (
          <form className="form" onSubmit={(event) => { event.preventDefault(); void resetDevice(); }}>
            {session.follower ? (
              <p>يُلغى ربط هذه النقطة التابعة في المركز ويُحرَّر رقمها، ثم يعود هذا الجهاز لشاشة الإعداد لتربطه من جديد (مثلاً بقاعدة بيانات خاصة). مبيعاتها السابقة تبقى في المركز.</p>
            ) : (
              <>
                <p>يُحذف تسجيل هذه النقطة في المركز، وتتوقف خدمة الجهاز وتُحذف ملفات التثبيت. قاعدة البيانات المحلية تبقى إلا إذا حددت حذفها.</p>
                <label className="check-line">
                  <input type="checkbox" checked={deleteDatabase} onChange={(event) => setDeleteDatabase(event.target.checked)} />
                  <span>حذف قاعدة البيانات المحلية</span>
                </label>
              </>
            )}
            <label className="check-line">
              <input type="checkbox" required />
              <span>أؤكد إعادة تهيئة هذا الجهاز</span>
            </label>
            {resetError ? <p className="form-error">{resetError}</p> : null}
            <button className="primary-button" type="submit" disabled={pending}>تأكيد إعادة التهيئة</button>
            <button className="ghost-button" type="button" onClick={() => setResetOpen(false)}>رجوع</button>
          </form>
        ) : (
          <div className="home-nav">
            {canViewUsers ? (
              <button className="home-nav-card" type="button" disabled={pending} onClick={() => setShowUsers(true)}>
                <span className="home-nav-icon" aria-hidden="true"><Users /></span>
                <span><strong>إدارة المستخدمين</strong></span>
              </button>
            ) : null}
            {canConfigureDrawer ? (
              <button className="home-nav-card" type="button" disabled={pending} onClick={() => setShowDenominations(true)}>
                <span className="home-nav-icon" aria-hidden="true"><Coins /></span>
                <span><strong>فئات النقد</strong></span>
              </button>
            ) : null}
            {canConfigureDevice ? (
              <button className="home-nav-card" type="button" disabled={pending} onClick={() => setShowDeviceSettings(true)}>
                <span className="home-nav-icon" aria-hidden="true"><Monitor /></span>
                <span><strong>القيم الأولية</strong></span>
              </button>
            ) : null}
            {canConfigureDevice ? (
              <button className="home-nav-card" type="button" disabled={pending} onClick={() => setShowRename(true)}>
                <span className="home-nav-icon" aria-hidden="true"><PencilLine /></span>
                <span>
                  <strong>إعادة تسمية الجهاز</strong>
                  <small>{deviceTitle}</small>
                </span>
              </button>
            ) : null}
            {canConfigureDevice ? (
              <button className="home-nav-card" type="button" disabled={pending} onClick={() => setShowLocations(true)}>
                <span className="home-nav-icon" aria-hidden="true"><MapPin /></span>
                <span>
                  <strong>تحديد المواقع</strong>
                  <small>موقع كل فرع على الخريطة</small>
                </span>
              </button>
            ) : null}
            {canConfigureDrawer ? (
              <button className="home-nav-card" type="button" disabled={pending} onClick={() => setShowMoneyPoints(true)}>
                <span className="home-nav-icon" aria-hidden="true"><HandCoins /></span>
                <span>
                  <strong>نقاط إرسال واستقبال المال</strong>
                  <small>تفعيل النقاط للإرسال والاستقبال</small>
                </span>
              </button>
            ) : null}
            {canManageStars ? (
              <button className="home-nav-card" type="button" disabled={pending} onClick={() => setShowStars(true)}>
                <span className="home-nav-icon" aria-hidden="true"><Star /></span>
                <span><strong>نجوم الزبائن</strong></span>
              </button>
            ) : null}
            {canManageStars ? (
              <button className="home-nav-card" type="button" disabled={pending} onClick={() => setShowRouting(true)}>
                <span className="home-nav-icon" aria-hidden="true"><UserCheck /></span>
                <span><strong>توجيه التحقق</strong></span>
              </button>
            ) : null}
            {canManageStars ? (
              <button className="home-nav-card" type="button" disabled={pending} onClick={() => setShowCardDesign(true)}>
                <span className="home-nav-icon" aria-hidden="true"><WalletCards /></span>
                <span><strong>تصميم بطاقة العضوية</strong></span>
              </button>
            ) : null}
            {isAdmin ? (
              <button className="home-nav-card" type="button" disabled={pending} onClick={() => setShowOperationLog(true)}>
                <span className="home-nav-icon" aria-hidden="true"><ScrollText /></span>
                <span><strong>سجل الترحيل</strong></span>
              </button>
            ) : null}
            {isAdmin && !session.follower ? (
              <button className="home-nav-card" type="button" disabled={pending} onClick={() => setShowCentral(true)}>
                <span className="home-nav-icon" aria-hidden="true"><Link2 /></span>
                <span><strong>الربط المركزي</strong></span>
              </button>
            ) : null}
            {isAdmin ? (
              <button className="home-nav-card" type="button" disabled={pending} onClick={() => setShowLicense(true)}>
                <span className="home-nav-icon" aria-hidden="true"><KeyRound /></span>
                <span><strong>ترخيص VellPOS</strong></span>
              </button>
            ) : null}
            {/* النقطة التابعة تعمل على المركز: لا ربط مركزي؛ إعادة التهيئة تلغي ربطها فقط (لا قاعدة محلية). */}
            {isAdmin ? (
              <button className="home-nav-card" type="button" disabled={pending} onClick={() => { setResetError(""); setDeleteDatabase(false); setResetOpen(true); }}>
                <span className="home-nav-icon" aria-hidden="true"><RotateCcw /></span>
                <span><strong>إعادة تهيئة النقطة</strong></span>
              </button>
            ) : null}
          </div>
        )}
      </section>
    );
  }

  return (
    <section className="card home-menu">
      <HomeBar />
      <div className="home-hello">
        <span className="home-hello-avatar" aria-hidden="true"><UserRound /></span>
        <span>
          <strong>مرحباً {user.displayName}</strong>
          <small>{user.branchName} · {user.stationName}</small>
        </span>
      </div>
      <dl className="home-facts">
        <div>
          <dt>المنشأة</dt>
          <dd>{user.businessName}</dd>
        </div>
        <div>
          <dt>الفرع</dt>
          <dd>{user.branchName}</dd>
        </div>
        <div>
          <dt>الكاونتر</dt>
          <dd>{user.stationName}</dd>
        </div>
        <div>
          <dt>الجهاز</dt>
          <dd>{user.deviceName}</dd>
        </div>
        <div>
          <dt>المستخدم</dt>
          <dd>{user.displayName}</dd>
        </div>
        <div>
          <dt>الدور / الأدوار</dt>
          <dd>{roleNames || "—"}</dd>
        </div>
      </dl>
      <div className="home-nav">
        {onInventory ? (
          <button className="home-nav-card home-nav-primary" type="button" onClick={onInventory}>
            <span className="home-nav-icon" aria-hidden="true"><ClipboardCheck /></span>
            <span>
              <strong>الجرد</strong>
              <small>جرد الأصناف والنواقص</small>
            </span>
          </button>
        ) : null}
        {canViewItems ? (
          <button className="home-nav-card" type="button" onClick={() => setShowPos(true)}>
            <span className="home-nav-icon" aria-hidden="true"><ShoppingCart /></span>
            <span><strong>نقطة البيع</strong></span>
          </button>
        ) : null}
        {canViewItems ? (
          <button className="home-nav-card" type="button" onClick={() => setShowItems(true)}>
            <span className="home-nav-icon" aria-hidden="true"><Package /></span>
            <span><strong>الأصناف</strong></span>
          </button>
        ) : null}
        {canReviewDrawer ? (
          <button className="home-nav-card" type="button" onClick={() => setShowAudit(true)}>
            <span className="home-nav-icon" aria-hidden="true"><ShieldCheck /></span>
            <span>
              <strong>التدقيق والمراجعة</strong>
              <small>المبيعات والأخطاء والجرد والنفقات والميزانيات</small>
            </span>
          </button>
        ) : null}
        {canManagePurchases ? (
          <button className="home-nav-card" type="button" onClick={() => setShowPurchases(true)}>
            <span className="home-nav-icon" aria-hidden="true"><Truck /></span>
            <span>
              <strong>الفواتير والتجار</strong>
              <small>فواتير الشراء ورصيد التجار</small>
            </span>
          </button>
        ) : null}
        {canManageTransfers ? (
          <button className="home-nav-card" type="button" onClick={() => setShowTransfers(true)}>
            <span className="home-nav-icon" aria-hidden="true"><ArrowLeftRight /></span>
            <span>
              <strong>تحويل بضاعة</strong>
              <small>التحويل بين الفروع والمستودع</small>
            </span>
          </button>
        ) : null}
        <button className="home-nav-card" type="button" onClick={() => setShowCustomers(true)}>
          <span className="home-nav-icon" aria-hidden="true"><UsersRound /></span>
          <span>
            <strong>الزبائن</strong>
            <small>إدارة الزبائن والحسابات</small>
          </span>
        </button>
        {isManager ? (
          <button className="home-nav-card" type="button" onClick={() => setShowAi(true)}>
            <span className="home-nav-icon" aria-hidden="true"><Sparkles /></span>
            <span>
              <strong>الذكاء الاصطناعي</strong>
              <small>اسأل عن بياناتك أو اطلب تعديلاً</small>
            </span>
          </button>
        ) : null}
        {isAdmin || canViewUsers || canConfigureDrawer || canConfigureDevice || canManageStars ? (
          <button className="home-nav-card" type="button" onClick={() => setShowSettings((open) => !open)}>
            <span className="home-nav-icon" aria-hidden="true"><Settings /></span>
            <span><strong>الإعدادات</strong></span>
          </button>
        ) : null}
      </div>
    </section>
  );
}

function HomeBar() {
  const [titleSlot, setTitleSlot] = useState<HTMLElement | null>(null);
  useLayoutEffect(() => {
    setTitleSlot(document.getElementById("app-title-slot"));
  }, []);
  if (!titleSlot) {
    return null;
  }

  return titleSlot ? createPortal(<span>الرئيسية</span>, titleSlot) : null;
}
