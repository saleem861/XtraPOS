import { useEffect, useLayoutEffect, useMemo, useState } from "react";
import { smartMembership } from "../membership/smartMembership";
import { createPortal } from "react-dom";
import { Barcode, CircleDollarSign, MessageCircle, CalendarClock, CalendarCog, IdCard, Archive, Banknote, BookOpen, CreditCard, FilePlus, FileSearch, Send, ArrowLeftRight, ChartNoAxesCombined, ContactRound, LayoutDashboard, PackagePlus, PackageSearch, UserRoundPlus, WalletCards, Zap, PencilLine, Sparkles, ClipboardCheck, ClipboardList, ListChecks, ListTodo, Coins, KeyRound, Link2, Monitor, Package, ReceiptText, RotateCcw, ScrollText, Settings, ShieldCheck, ShoppingCart, Star, TrendingUp, Truck, TriangleAlert, UserCheck, UserRound, Users, UsersRound, Wallet, Landmark, MapPin, HandCoins, Award, Target, Gift, Trophy, MessageSquareWarning } from "lucide-react";
import { deviceHeaders } from "../api/client";
import { createPayrollClient } from "../api/payroll";
import { createItemCreateClient } from "../api/itemCreate";
import { createItemClient } from "../api/items";
import { getLicenseGate, refreshLicenseGate, type LicenseGate } from "../api/license";
import { clearFollowerDevice, releaseFollowerDevice } from "../api/centralHost";
import { clearPersistedDevice } from "../storage/deviceConfig";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { AiAssistantScreen } from "./AiAssistantScreen";
import { JaafarScreen } from "./JaafarScreen";
import { useJaafarMine } from "./useJaafarMine";
import { alertsOn, useAttendanceAlerts } from "./AttendanceChecks";
import { AttendanceCard, useMyAttendance } from "./AttendanceCard";
import { AttendanceLogScreen } from "./AttendanceLogScreen";
import { AttendanceManageScreen } from "./AttendanceManageScreen";
import { AttendanceSettingsScreen } from "./AttendanceSettingsScreen";
import { LeadAlertBar, TaskReminderBar, useLeadAlerts } from "./DailyTaskAlerts";
import { screenReady } from "./waitingActivity";
import { DailyTasksCard, MyTasksScreen, useMyTasks } from "./DailyTasks";
import { DailyTasksFollowScreen } from "./DailyTasksFollowScreen";
import { DailyTasksSetupScreen } from "./DailyTasksSetupScreen";
import { CustomersMenuScreen, type CustomersMenuView } from "./CustomersMenuScreen";
import { HOME_GROUP, HomeShortcutsDock, HomeShortcutsSettingsScreen, useHomeShortcutIds, type HomeShortcut } from "./HomeShortcuts";
import { ScreenHeader } from "./ScreenHeader";
import { takeRequestedScreen } from "./OpenInNewWindow";
import { MyPayScreen, takePayslipToken, useMyPay } from "./MyPayScreen";
import { PayrollScreen } from "./PayrollScreen";
import { CentralSetupScreen } from "./CentralSetupScreen";
import { ItemCatalogScreen } from "./ItemCatalogScreen";
import { ItemCreateScreen } from "./ItemCreateScreen";
import { ItemCostScreen } from "./ItemCostScreen";
import { ItemsMenuScreen } from "./ItemsMenuScreen";
import { LabelPrintScreen } from "./LabelPrintScreen";
import { PosScreen, type PosShortcutAction } from "./PosScreen";
import { drawerActionsFor } from "./DrawerActionsMenu";
import { canOpenInventory } from "../inventory/inventoryRules";
import { OperationLogScreen } from "./OperationLogScreen";
import { UserManagementScreen } from "./UserManagementScreen";
import { CashDenominationScreen } from "./CashDenominationScreen";
import { CashDrawerReviewScreen } from "./CashDrawerReviewScreen";
import { DeviceInitialValuesScreen } from "./DeviceInitialValuesScreen";
import { DeviceRenameScreen } from "./DeviceRenameScreen";
import { EmployeeCashErrorsScreen } from "./EmployeeCashErrorsScreen";
import { CashExpensesReviewScreen } from "./CashExpensesReviewScreen";
import { renameCloudBranch } from "../api/cloud";
import { useCloudNotice } from "./CloudNotice";
import { WhatsAppInboxScreen } from "./WhatsAppInboxScreen";
import { CashBudgetsReviewScreen } from "./CashBudgetsReviewScreen";
import { StaffAuditScreen } from "./StaffAuditScreen";
import { CashDrawerMovementsScreen } from "./CashDrawerMovementsScreen";
import { SalesInquiryScreen } from "./SalesInquiryScreen";
import { ProfitLossScreen } from "./ProfitLossScreen";
import { FixedCostsScreen } from "./FixedCostsScreen";
import { BranchLocationsScreen } from "./BranchLocationsScreen";
import { OffersScreen } from "./OffersScreen";
import { SalesTargetsReportScreen, SalesTargetsSettingsScreen } from "./SalesTargets";
import { ComplaintsBadge, CustomerComplaintsScreen, OPEN_COMPLAINTS } from "./CustomerFeedback";
import { SecretItemsAlarm } from "./SecretItems";
import { isPhoneUi } from "../centralHost/mobile";
import { MoneyPointsScreen } from "./MoneyPointsScreen";
import { CustomerStarsSettingsScreen } from "./CustomerStarsSettingsScreen";
import { MembershipRoutingAuditScreen } from "./MembershipRoutingAuditScreen";
import { MembershipRoutingSettingsScreen } from "./MembershipRoutingSettingsScreen";
import { MembershipCardDesignScreen } from "./MembershipCardDesignScreen";
import { QuickItemsSettingsScreen } from "./QuickItemsSettingsScreen";
import { LicenseScreen } from "./LicenseScreen";
import { PurchasesScreen, type PurchasesStart } from "./PurchasesScreen";
import { TransfersScreen, type TransfersStart } from "./TransfersScreen";

/** صفحة «بطاقتي» مفتوحة من التطبيق: تُظهر زر العودة إليه. */
export const membershipCardFromApp = "/membership/card?app=1";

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
  // «اختصارات»: البطاقة الداخلية التي تُفتح مباشرة داخل شاشة البيع/الفواتير/التحويلات.
  const [posAction, setPosAction] = useState<PosShortcutAction | undefined>(undefined);
  const [purchasesStart, setPurchasesStart] = useState<PurchasesStart>("menu");
  const [transfersStart, setTransfersStart] = useState<TransfersStart>("menu");
  const [openStamp, setOpenStamp] = useState(0);
  const [showSettings, setShowSettings] = useState(false);
  const [showUsers, setShowUsers] = useState(false);
  const [showCentral, setShowCentral] = useState(false);
  const [showCustomers, setShowCustomers] = useState(false);
  const [customersView, setCustomersView] = useState<CustomersMenuView>("menu");
  const [showUiSettings, setShowUiSettings] = useState(false);
  const [shortcutIds, setShortcutIds] = useHomeShortcutIds(user.userId);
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
  const [showStaffAudit, setShowStaffAudit] = useState(false);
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
  const [showJaafar, setShowJaafar] = useState(false);
  const [showWhatsApp, setShowWhatsApp] = useState(false);
  const [attendanceView, setAttendanceView] = useState<"log" | "manage" | "settings" | null>(null);
  // رقم الواتساب المشترك لا يخص محلات التسجيل السحابي.
  const cloudShop = useCloudNotice(session) !== null;
  const attendance = useMyAttendance(session, user.userId);
  const [tasksView, setTasksView] = useState<"mine" | "follow" | "setup" | null>(null);
  const dailyTasks = useMyTasks(session, user.userId);
  // رمز سند مسحه الموظف بهاتفه يفتح «مستحقاتي» عليه بعد دخوله.
  const [payslip, setPayslip] = useState(takePayslipToken);
  const [payView, setPayView] = useState<"mine" | "manage" | null>(payslip ? "mine" : null);
  const payClient = useMemo(() => createPayrollClient(session), [session]);
  const myPay = useMyPay(payClient);
  const [showTargets, setShowTargets] = useState(false);
  const [showOffers, setShowOffers] = useState(false);
  const [showItemCost, setShowItemCost] = useState(false);
  const [showLabels, setShowLabels] = useState(false);
  const [showTargetsReport, setShowTargetsReport] = useState(false);
  const [showComplaints, setShowComplaints] = useState(false);
  const [resetOpen, setResetOpen] = useState(false);
  const [licenseGate, setLicenseGate] = useState<LicenseGate | null>(null);
  const [licenseChecking, setLicenseChecking] = useState(false);
  const [deleteDatabase, setDeleteDatabase] = useState(false);
  const [resetError, setResetError] = useState("");
  const client = useMemo(() => createItemClient(session), [session]);
  const formClient = useMemo(() => createItemCreateClient(session), [session]);
  const roleNames = user.roles.map((role) => role.roleName).join("، ");
  const isAdmin = user.permissions.includes("System.Administer");
  const jaafar = useJaafarMine(session);
  const canViewPayroll = isAdmin || user.permissions.includes("Payroll.View");
  const canViewItems = isAdmin || user.permissions.includes("Items.View");
  const canViewUsers = isAdmin || user.permissions.includes("Users.View");
  const canReviewDrawer = isAdmin || user.permissions.includes("CashDrawer.Review") || user.roles.some((role) => role.roleCode === "Supervisor" || role.roleCode === "Admin");
  const canConfigureDrawer = isAdmin || user.permissions.includes("CashDrawer.Configure") || user.roles.some((role) => role.roleCode === "Supervisor" || role.roleCode === "Admin");
  const canCreateItems = isAdmin || user.permissions.includes("Items.Create");
  const canDeactivateItems = isAdmin || user.permissions.includes("Items.Deactivate");
  const canCorrectItemQuantity = isAdmin || user.permissions.includes("Inventory.CorrectQuantity");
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
  // «الإعدادات» (ومعها «تنظيم الواجهة») كما كانت: لمن يملك إعداداً واحداً على الأقل، لا للكاشير.
  // «أهداف البائعين» و«شكاوى الزبائن»: مدير النظام والمدير والمشرف.
  const isLead = isManager || canReviewDrawer;
  const leadAlerts = useLeadAlerts(dailyTasks.client, isLead && dailyTasks.running && !tasksView);
  const managesAttendance = attendance.mine?.enabled === true && (isLead || attendance.mine.approver === true);
  const attendanceAlerts = useAttendanceAlerts(attendance.client, managesAttendance && alertsOn(attendance.mine?.settings), attendance.mine?.now)?.alerts.reduce((total, alert) => total + alert.count, 0) ?? 0;
  const canOpenSettings = isLead || isAdmin || canViewUsers || canConfigureDrawer || canConfigureDevice || canManageStars;
  const canManageCustomers = isAdmin || user.permissions.includes("Customers.Manage");
  const canCreateCustomers = canManageCustomers || user.permissions.includes("Customers.Create");
  const canViewCustomers = canCreateCustomers || user.permissions.includes("Customers.View");
  // بطاقة «الزبائن» لمن تعمل له بطاقة واحدة داخلها على الأقل («مشتريات الزبون» لمن يبيع).
  const canOpenCustomers = canViewCustomers || user.permissions.includes("POS.Sell");

  function openPos(action?: PosShortcutAction) {
    setPosAction(action);
    setOpenStamp(Date.now());
    setShowPos(true);
  }

  function openPurchases(start: PurchasesStart) {
    setPurchasesStart(start);
    setOpenStamp(Date.now());
    setShowPurchases(true);
  }

  function openTransfers(start: TransfersStart) {
    setTransfersStart(start);
    setOpenStamp(Date.now());
    setShowTransfers(true);
  }

  function openCustomers(view: CustomersMenuView) {
    setCustomersView(view);
    setShowCustomers(true);
  }

  // كل البطاقات التي تظهر لهذا المستخدم (الخارجية في الرئيسية والداخلية في قوائمها)، لـ«تنظيم الواجهة» و«اختصارات».
  const ITEMS = "الأصناف";
  const CUSTOMERS = "الزبائن";
  const POS = "نقطة البيع";
  const DRAWER = "الجرار";
  const PURCHASES = "الفواتير والتجار";
  const TRANSFERS = "تحويل بضاعة";
  const drawerActions = drawerActionsFor(user.permissions);
  const drawerCardHint = [
    "العد",
    ...(drawerActions.includes("send") ? ["الإرسال", "الاستقبال"] : []),
    ...(drawerActions.includes("budget") ? ["الميزانية"] : []),
    ...(drawerActions.includes("expense") ? ["النفقات"] : []),
  ].join(" و");
  const AUDIT = "التدقيق والمراجعة";
  const SETTINGS = "الإعدادات";
  const allShortcuts: HomeShortcut[] = [
    ...(onInventory ? [{ id: "home.inventory", group: HOME_GROUP, title: "الجرد", description: "جرد الأصناف والنواقص", icon: ClipboardCheck, open: onInventory }] : []),
    ...(attendance.mine?.enabled ? [{ id: "home.attendanceLog", group: HOME_GROUP, title: "سجل دوامي", description: "حضوري وانصرافي وطلباتي", icon: CalendarClock, open: () => setAttendanceView("log") }] : []),
    ...(dailyTasks.mine ? [{ id: "home.tasks", group: HOME_GROUP, title: dailyTasks.mine.title, description: "المطلوب مني في هذه الوردية", icon: ListTodo, open: () => setTasksView("mine") }] : []),
    ...(myPay.summary?.shown ? [{ id: "home.myPay", group: HOME_GROUP, title: "مستحقاتي", description: "أجري وقسائمي وتوقيع الاستلام", icon: ReceiptText, open: () => setPayView("mine") }] : []),
    ...(canViewPayroll ? [{ id: "home.payroll", group: HOME_GROUP, title: "الرواتب والمستحقات", description: "الاعتماد والدفع والقسائم والتوقيعات", icon: HandCoins, open: () => setPayView("manage") }] : []),
    ...(canViewItems ? [
      { id: "home.pos", group: HOME_GROUP, title: "نقطة البيع", icon: ShoppingCart, open: () => openPos() },
      { id: "home.items", group: HOME_GROUP, title: "الأصناف", icon: Package, open: () => setShowItems(true) },
    ] : []),
    ...(canReviewDrawer ? [{ id: "home.audit", group: HOME_GROUP, title: "التدقيق والمراجعة", icon: ShieldCheck, open: () => setShowAudit(true) }] : []),
    ...(canManagePurchases ? [{ id: "home.purchases", group: HOME_GROUP, title: "الفواتير والتجار", description: "فواتير الشراء ورصيد التجار", icon: Truck, open: () => openPurchases("menu") }] : []),
    ...(canManageTransfers ? [{ id: "home.transfers", group: HOME_GROUP, title: "تحويل بضاعة", description: "التحويل بين الفروع والمستودع", icon: ArrowLeftRight, open: () => openTransfers("menu") }] : []),
    ...(canOpenCustomers ? [{ id: "home.customers", group: HOME_GROUP, title: "الزبائن", description: "إدارة الزبائن والحسابات", icon: UsersRound, open: () => openCustomers("menu") }] : []),
    ...(canManageCustomers && !cloudShop ? [{ id: "home.whatsapp", group: HOME_GROUP, title: "رسائل واتساب", description: "ما يصل رقم واتساب من رسائل", icon: MessageCircle, open: () => setShowWhatsApp(true) }] : []),
    ...(isManager ? [{ id: "home.ai", group: HOME_GROUP, title: isAdmin ? "جعفر" : "الذكاء الاصطناعي", description: isAdmin ? "اسأله عن المحلات والموظفين" : "اسأل عن بياناتك", icon: Sparkles, open: () => setShowAi(true) }] : []),
    ...(jaafar.allowed && !isAdmin ? [{ id: "home.jaafar", group: HOME_GROUP, title: "جعفر", description: "اسأله عن فرعك ومهامك", icon: Sparkles, open: () => setShowJaafar(true) }] : []),
    ...(canOpenSettings ? [{ id: "home.settings", group: HOME_GROUP, title: "الإعدادات", icon: Settings, open: () => setShowSettings(true) }] : []),
    ...(canViewItems ? [{ id: "items.browse", group: ITEMS, title: "استعراض الأصناف", description: "بحث وتفاصيل الصنف وأسعاره ومخزونه", icon: PackageSearch, open: () => { setShowItems(true); setShowCatalog(true); } }] : []),
    ...(canViewItems ? [{ id: "items.labels", group: ITEMS, title: "طباعة الباركود", description: "ملصقات بالاسم والرقم والسعر", icon: Barcode, open: () => { setShowItems(true); setShowLabels(true); } }] : []),
    ...(canViewItems && canManagePurchases ? [{ id: "items.cost", group: ITEMS, title: "تكلفة صنف", description: "بكم ورد الصنف ومن أي تاجر", icon: CircleDollarSign, open: () => { setShowItems(true); setShowItemCost(true); } }] : []),
    ...(canViewItems && canCreateItems ? [{ id: "items.add", group: ITEMS, title: "إضافة صنف", description: "تعريف صنف جديد بأسعاره وتصنيفه", icon: PackagePlus, open: () => { setShowItems(true); setShowAddItem(true); } }] : []),
    ...(canViewItems && canManageQuickItems ? [{ id: "items.quick", group: ITEMS, title: "الأصناف السريعة", description: "أزرار الأصناف في شاشة البيع", icon: Zap, open: () => { setShowItems(true); setShowQuickItems(true); } }] : []),
    ...(canViewItems && isLead ? [{ id: "items.offers", group: ITEMS, title: "العروض والحزم", description: "حزمة أصناف أو كمية بسعر خاص", icon: Gift, open: () => { setShowItems(true); setShowOffers(true); } }] : []),
    ...(canViewItems ? [
      { id: "pos.drawer", group: POS, title: "الجرار", description: "بطاقات الجرار: العد والإرسال والاستقبال", icon: Banknote, open: () => openPos("drawer") },
      { id: "pos.sales", group: POS, title: "المبيعات", description: "مبيعات هذه النقطة", icon: ReceiptText, open: () => openPos("sales") },
      { id: "pos.held", group: POS, title: "المحفوظات", description: "الطلبات المحفوظة", icon: Archive, open: () => openPos("held") },
    ] : []),
    ...(canViewItems && canOpenInventory(user.permissions) ? [{ id: "pos.inventory", group: POS, title: "الجرد", description: "جرد الأصناف والنواقص", icon: PackageSearch, open: () => openPos("inventory") }] : []),
    ...(canViewItems ? [{ id: "drawer.count", group: DRAWER, title: "عد الجرار", description: "اختيار نوع الجرد وفتح الدرج", icon: Coins, open: () => openPos("count") }] : []),
    ...(canViewItems && drawerActions.includes("send") ? [
      { id: "drawer.send", group: DRAWER, title: "إرسال مبلغ", description: "تحويل مبلغ إلى نقطة أخرى", icon: Send, open: () => openPos("send") },
      { id: "drawer.receive", group: DRAWER, title: "استقبال مبلغ", description: "استلام مبلغ محوَّل إليك", icon: HandCoins, open: () => openPos("receive") },
    ] : []),
    ...(canViewItems && drawerActions.includes("budget") ? [{ id: "drawer.budget", group: DRAWER, title: "ميزانية", description: "تسجيل ميزانية من الجرار", icon: Landmark, open: () => openPos("budget") }] : []),
    ...(canViewItems && drawerActions.includes("expense") ? [{ id: "drawer.expense", group: DRAWER, title: "نفقات", description: "دفع نفقة من الجرار", icon: Wallet, open: () => openPos("expense") }] : []),
    ...(canManagePurchases ? [
      { id: "purchases.new", group: PURCHASES, title: "إضافة فاتورة", description: "فاتورة شراء جديدة من تاجر", icon: FilePlus, open: () => openPurchases("new") },
      { id: "purchases.browse", group: PURCHASES, title: "استعراض الفواتير", icon: FileSearch, open: () => openPurchases("browse") },
      { id: "purchases.balance", group: PURCHASES, title: "رصيد التاجر", icon: BookOpen, open: () => openPurchases("balance") },
      { id: "purchases.payments", group: PURCHASES, title: "دفع التجار", icon: CreditCard, open: () => openPurchases("payments") },
      { id: "purchases.register", group: PURCHASES, title: "الدفعات", description: "كل ما دُفع للتجار وغيرهم، نقداً وشيكات", icon: Banknote, open: () => openPurchases("register") },
    ] : []),
    ...(canManageTransfers ? [
      { id: "transfers.new", group: TRANSFERS, title: "تحويل بضاعة جديد", description: "من فرع إلى فرع أو مستودع", icon: ArrowLeftRight, open: () => openTransfers("new") },
      { id: "transfers.browse", group: TRANSFERS, title: "استعراض التحويلات", description: "والواردة بانتظار الاستلام", icon: ClipboardList, open: () => openTransfers("browse") },
    ] : []),
    ...(canCreateCustomers ? [{ id: "customers.add", group: CUSTOMERS, title: "إضافة زبون جديد", icon: UserRoundPlus, open: () => openCustomers("add") }] : []),
    ...(canViewCustomers ? [{ id: "customers.browse", group: CUSTOMERS, title: "استعراض الزبائن", icon: ContactRound, open: () => openCustomers("browse") }] : []),
    ...(canViewCustomers || user.permissions.includes("POS.Sell") ? [{ id: "customers.purchases", group: CUSTOMERS, title: "مشتريات الزبون", icon: ChartNoAxesCombined, open: () => openCustomers("purchases") }] : []),
    ...(canViewCustomers ? [{ id: "customers.debts", group: CUSTOMERS, title: "ديون الزبائن", icon: WalletCards, open: () => openCustomers("debts") }] : []),
    ...(canReviewDrawer ? [
      { id: "audit.sales", group: AUDIT, title: "المبيعات", description: "مراجعة المبيعات وتصديرها", icon: ReceiptText, open: () => setShowSales(true) },
      { id: "audit.errors", group: AUDIT, title: "الأخطاء", description: "أخطاء الموظفين بالجرار وتسويتها", icon: TriangleAlert, open: () => setShowErrors(true) },
      { id: "audit.drawer", group: AUDIT, title: "مراجعة الجرد", description: "عمليات جرار كل الفروع", icon: ClipboardList, open: () => setShowDrawerReview(true) },
      { id: "audit.expenses", group: AUDIT, title: "النفقات", description: "تدقيق النفقات وعكسها", icon: Wallet, open: () => setShowExpenses(true) },
      { id: "audit.budgets", group: AUDIT, title: "الميزانيات", description: "تدقيق الميزانيات وعكس الحركة", icon: Landmark, open: () => setShowBudgets(true) },
      { id: "audit.moves", group: AUDIT, title: "حركات الجرار", description: "التحويلات والنفقات والميزانيات لنقطة", icon: ArrowLeftRight, open: () => setShowDrawerMoves(true) },
      { id: "audit.routing", group: AUDIT, title: "التحقق", description: "من ظهرت له شاشة التحقق ونتيجتها", icon: UserCheck, open: () => setShowRoutingAudit(true) },
      { id: "audit.staff", group: AUDIT, title: "التدقيق المالي", description: "فحوص التدقيق وتقييم الموظفين من 100", icon: Award, open: () => setShowStaffAudit(true) },
    ] : []),
    ...(isLead ? [
      { id: "audit.targets", group: AUDIT, title: "أهداف الموظفين", description: "نتائج الأهداف لكل شيفت وموظف", icon: Trophy, open: () => setShowTargetsReport(true) },
      { id: "home.complaints", group: HOME_GROUP, title: "شكاوى الزبائن", description: "ملاحظات الجودة والسعر والإجراء", icon: MessageSquareWarning, open: () => setShowComplaints(true) },
      ...(managesAttendance ? [{ id: "home.attendanceManage", group: HOME_GROUP, title: "إدارة الدوام", description: "الحضور والطلبات والتقارير", icon: CalendarCog, open: () => setAttendanceView("manage") }] : []),
      ...(attendance.mine ? [{ id: "settings.attendance", group: SETTINGS, title: "إعدادات الدوام", icon: CalendarCog, open: () => setAttendanceView("settings") }] : []),
      ...(dailyTasks.running ? [{ id: "home.tasksFollow", group: HOME_GROUP, title: "متابعة المهمات", description: "المنجز والمتأخر وما تعذر", icon: ListChecks, open: () => setTasksView("follow") }] : []),
      ...(isManager ? [{ id: "settings.tasks", group: SETTINGS, title: "إعدادات المهمات والنماذج", icon: ListTodo, open: () => setTasksView("setup") }] : []),
      { id: "settings.targets", group: SETTINGS, title: "أهداف البائعين", description: "أهداف الشيفت والموظفين", icon: Target, open: () => setShowTargets(true) },
      { id: "settings.offers", group: SETTINGS, title: "العروض والحزم", description: "حزمة أصناف أو كمية بسعر خاص", icon: Gift, open: () => setShowOffers(true) },
    ] : []),
    ...(canReviewDrawer && canSeeProfit ? [
      { id: "audit.profit", group: AUDIT, title: "تقرير الربح والخسارة", description: "النتيجة وسببها والتوصية", icon: TrendingUp, open: () => setShowProfitLoss(true) },
      { id: "audit.fixedCosts", group: AUDIT, title: "التكاليف الثابتة", description: "إيجار، اتصالات، ضريبة", icon: Wallet, open: () => setShowFixedCosts(true) },
    ] : []),
    ...(canViewUsers ? [{ id: "settings.users", group: SETTINGS, title: "إدارة المستخدمين", icon: Users, open: () => setShowUsers(true) }] : []),
    ...(canConfigureDrawer ? [{ id: "settings.denominations", group: SETTINGS, title: "فئات النقد", icon: Coins, open: () => setShowDenominations(true) }] : []),
    ...(canConfigureDevice ? [
      { id: "settings.initialValues", group: SETTINGS, title: "القيم الأولية", icon: Monitor, open: () => setShowDeviceSettings(true) },
      { id: "settings.rename", group: SETTINGS, title: "إعادة تسمية الجهاز", icon: PencilLine, open: () => setShowRename(true) },
      { id: "settings.locations", group: SETTINGS, title: "تحديد المواقع", description: "موقع كل فرع على الخريطة", icon: MapPin, open: () => setShowLocations(true) },
    ] : []),
    ...(canConfigureDrawer ? [{ id: "settings.moneyPoints", group: SETTINGS, title: "نقاط إرسال واستقبال المال", icon: HandCoins, open: () => setShowMoneyPoints(true) }] : []),
    ...(canManageStars ? [
      { id: "settings.stars", group: SETTINGS, title: "نجوم الزبائن", icon: Star, open: () => setShowStars(true) },
      { id: "settings.routing", group: SETTINGS, title: "توجيه التحقق", icon: UserCheck, open: () => setShowRouting(true) },
      ...(smartMembership.enabled ? [{ id: "settings.cardDesign", group: SETTINGS, title: "تصميم بطاقة العضوية", icon: WalletCards, open: () => setShowCardDesign(true) }] : []),
    ] : []),
    ...(isAdmin ? [{ id: "settings.operationLog", group: SETTINGS, title: "سجل الترحيل", icon: ScrollText, open: () => setShowOperationLog(true) }] : []),
    ...(isAdmin && !session.follower ? [{ id: "settings.central", group: SETTINGS, title: "الربط المركزي", icon: Link2, open: () => setShowCentral(true) }] : []),
    ...(isAdmin ? [{ id: "settings.license", group: SETTINGS, title: "ترخيص VellPOS", icon: KeyRound, open: () => setShowLicense(true) }] : []),
  ];
  const activeShortcuts = shortcutIds
    .map((id) => allShortcuts.find((shortcut) => shortcut.id === id))
    .filter((shortcut): shortcut is HomeShortcut => Boolean(shortcut));

  // الواجهة جاهزة فور ظهورها: أعداد البطاقات والتنبيهات تصل بصمت.
  useEffect(() => screenReady(), []);

  // نافذة فُتحت من «فتح بنافذة جديدة»: تفتح الشاشة المطلوبة مباشرة (إن كانت ضمن صلاحيات هذا المستخدم).
  useEffect(() => {
    const requested = takeRequestedScreen();
    if (!requested) return;
    if (requested === "settings.ui") {
      if (canOpenSettings) {
        setShowSettings(true);
        setShowUiSettings(true);
      }
      return;
    }
    allShortcuts.find((shortcut) => shortcut.id === requested)?.open();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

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
      setShowUiSettings(false);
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
      setShowJaafar(false);
      setShowWhatsApp(false);
      setAttendanceView(null);
      setTasksView(null);
      setPayView(null);
      setPayslip(null);
      setShowTargets(false);
      setShowOffers(false);
      setShowItemCost(false);
      setShowLabels(false);
      setShowTargetsReport(false);
      setShowComplaints(false);
      setResetOpen(false);
    };
    window.addEventListener("xtrapos-home", home);
    // شارة «شكاوى» في الهيدر: تفتح القائمة من أي شاشة.
    const complaints = () => {
      home();
      window.dispatchEvent(new Event("xtrapos-home"));
      setShowComplaints(true);
    };
    window.addEventListener(OPEN_COMPLAINTS, complaints);
    return () => {
      window.removeEventListener("xtrapos-home", home);
      window.removeEventListener(OPEN_COMPLAINTS, complaints);
    };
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
    return <PosScreen key={`${posAction ?? "pos"}-${openStamp}`} session={session} user={user} initialAction={posAction} onBack={() => setShowPos(false)} onLogout={onLogout} />;
  }

  if (attendanceView) {
    const back = () => {
      setAttendanceView(null);
      void attendance.load();
    };
    if (attendanceView === "manage" && managesAttendance) return <AttendanceManageScreen session={session} user={user} onBack={back} />;
    if (attendanceView === "settings" && isLead) return <AttendanceSettingsScreen session={session} onBack={back} />;
    return <AttendanceLogScreen session={session} user={user} onBack={back} />;
  }

  if (payView) {
    const back = () => {
      setPayView(null);
      setPayslip(null);
      void myPay.load();
    };
    if (payView === "manage" && canViewPayroll) return <PayrollScreen session={session} user={user} onBack={back} />;
    return <MyPayScreen session={session} client={payClient} token={payslip} onBack={back} />;
  }

  if (tasksView) {
    const back = () => {
      setTasksView(null);
      void dailyTasks.load();
    };
    if (tasksView === "follow" && isLead) return <DailyTasksFollowScreen session={session} onBack={back} />;
    if (tasksView === "setup" && isManager) return <DailyTasksSetupScreen session={session} onBack={back} />;
    return <MyTasksScreen client={dailyTasks.client} outbox={dailyTasks.outbox} owner={dailyTasks.owner} initial={dailyTasks.mine} onBack={back}
      onInventory={onInventory || (canViewItems && canOpenInventory(user.permissions)) ? () => { setTasksView(null); if (onInventory) onInventory(); else openPos("inventory"); } : undefined} />;
  }

  if (showWhatsApp && canManageCustomers) {
    return <WhatsAppInboxScreen session={session} onBack={() => setShowWhatsApp(false)} />;
  }

  // «جعفر» لمدير النظام ولمن سمح له من الموظفين؛ ويبقى لباقي المديرين شاشة الأسئلة.
  if (showJaafar || (showAi && isAdmin)) {
    return <JaafarScreen session={session} onBack={() => { setShowAi(false); setShowJaafar(false); void jaafar.load(); }} />;
  }

  if (showAi && isManager) {
    return <AiAssistantScreen session={session} onBack={() => setShowAi(false)} />;
  }

  if (showPurchases && canManagePurchases) {
    return <PurchasesScreen key={`${purchasesStart}-${openStamp}`} session={session} userName={user.displayName} canReversePayment={canReversePayment} start={purchasesStart} onBack={() => setShowPurchases(false)} />;
  }

  if (showTransfers && canManageTransfers) {
    return <TransfersScreen key={`${transfersStart}-${openStamp}`} session={session} userName={user.displayName} start={transfersStart} onBack={() => setShowTransfers(false)} />;
  }

  if (showItems && showLabels && canViewItems) {
    return (
      <LabelPrintScreen
        session={session}
        canSetup={isLead}
        canUseInvoices={canManagePurchases}
        renderItem={(itemId, close) => <ItemCreateScreen key={itemId} mode="edit" itemId={itemId} session={session} client={formClient} catalog={client} canManageLists={canManageItemLists} canCorrectQuantity={canCorrectItemQuantity} onBack={close} />}
        onBack={() => setShowLabels(false)}
      />
    );
  }

  if (showItems && showItemCost && canManagePurchases) {
    return <ItemCostScreen session={session} onBack={() => setShowItemCost(false)} />;
  }

  if (showItems && showOffers && isLead) {
    return <OffersScreen session={session} onBack={() => setShowOffers(false)} />;
  }

  if (showItems && showQuickItems && canManageQuickItems) {
    return <QuickItemsSettingsScreen session={session} onBack={() => setShowQuickItems(false)} />;
  }

  if (showItems && showAddItem && canCreateItems) {
    return <ItemCreateScreen session={session} canManageLists={canManageItemLists} canCorrectQuantity={canCorrectItemQuantity} onBack={() => setShowAddItem(false)} />;
  }

  if (showItems && showCatalog && canViewItems) {
    return <ItemCatalogScreen client={client} formClient={formClient} canManageLists={canManageItemLists} canDeactivate={canDeactivateItems} canCorrectQuantity={canCorrectItemQuantity} onHome={() => setShowCatalog(false)} />;
  }

  if (showItems && canViewItems) {
    return (
      <ItemsMenuScreen
        onBack={() => setShowItems(false)}
        onBrowse={() => setShowCatalog(true)}
        onLabels={() => setShowLabels(true)}
        onItemCost={canManagePurchases ? () => setShowItemCost(true) : undefined}
        onAddItem={canCreateItems ? () => setShowAddItem(true) : undefined}
        onQuickItems={canManageQuickItems ? () => setShowQuickItems(true) : undefined}
        onOffers={isLead ? () => setShowOffers(true) : undefined}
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
    return <CustomersMenuScreen key={customersView} session={session} user={user} initialView={customersView} onBack={() => setShowCustomers(false)} />;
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

  if (showStaffAudit && canReviewDrawer) {
    return <StaffAuditScreen session={session} user={user} onBack={() => setShowStaffAudit(false)} />;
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

  if (showTargetsReport && isLead) {
    return <SalesTargetsReportScreen session={session} onBack={() => setShowTargetsReport(false)} />;
  }

  if (showComplaints && isLead) {
    return <CustomerComplaintsScreen session={session} onBack={() => setShowComplaints(false)} />;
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
          <button className="home-nav-card" type="button" data-screen="audit.sales" onClick={() => setShowSales(true)}>
            <span className="home-nav-icon" aria-hidden="true"><ReceiptText /></span>
            <span>
              <strong>المبيعات</strong>
              <small>مراجعة المبيعات وتصديرها</small>
            </span>
          </button>
          <button className="home-nav-card" type="button" data-screen="audit.errors" onClick={() => setShowErrors(true)}>
            <span className="home-nav-icon" aria-hidden="true"><TriangleAlert /></span>
            <span>
              <strong>الأخطاء</strong>
              <small>أخطاء الموظفين بالجرار وتسويتها</small>
            </span>
          </button>
          <button className="home-nav-card" type="button" data-screen="audit.drawer" onClick={() => setShowDrawerReview(true)}>
            <span className="home-nav-icon" aria-hidden="true"><ClipboardList /></span>
            <span>
              <strong>مراجعة الجرد</strong>
              <small>عمليات جرار كل الفروع</small>
            </span>
          </button>
          <button className="home-nav-card" type="button" data-screen="audit.expenses" onClick={() => setShowExpenses(true)}>
            <span className="home-nav-icon" aria-hidden="true"><Wallet /></span>
            <span>
              <strong>النفقات</strong>
              <small>تدقيق النفقات وعكسها</small>
            </span>
          </button>
          <button className="home-nav-card" type="button" data-screen="audit.budgets" onClick={() => setShowBudgets(true)}>
            <span className="home-nav-icon" aria-hidden="true"><Landmark /></span>
            <span>
              <strong>الميزانيات</strong>
              <small>تدقيق الميزانيات وعكس الحركة</small>
            </span>
          </button>
          <button className="home-nav-card" type="button" data-screen="audit.moves" onClick={() => setShowDrawerMoves(true)}>
            <span className="home-nav-icon" aria-hidden="true"><ArrowLeftRight /></span>
            <span>
              <strong>حركات الجرار</strong>
              <small>التحويلات والنفقات والميزانيات لنقطة</small>
            </span>
          </button>
          <button className="home-nav-card" type="button" data-screen="audit.routing" onClick={() => setShowRoutingAudit(true)}>
            <span className="home-nav-icon" aria-hidden="true"><UserCheck /></span>
            <span>
              <strong>التحقق</strong>
              <small>من ظهرت له شاشة التحقق ونتيجتها</small>
            </span>
          </button>
          <button className="home-nav-card" type="button" data-screen="audit.staff" onClick={() => setShowStaffAudit(true)}>
            <span className="home-nav-icon" aria-hidden="true"><Award /></span>
            <span>
              <strong>التدقيق المالي</strong>
              <small>فحوص التدقيق وتقييم الموظفين من 100</small>
            </span>
          </button>
          {isLead ? (
            <button className="home-nav-card" type="button" data-screen="audit.targets" onClick={() => setShowTargetsReport(true)}>
              <span className="home-nav-icon" aria-hidden="true"><Trophy /></span>
              <span>
                <strong>أهداف الموظفين</strong>
                <small>نتائج الأهداف لكل شيفت وموظف</small>
              </span>
            </button>
          ) : null}
          {canSeeProfit ? (
            <button className="home-nav-card" type="button" data-screen="audit.profit" onClick={() => setShowProfitLoss(true)}>
              <span className="home-nav-icon" aria-hidden="true"><TrendingUp /></span>
              <span>
                <strong>تقرير الربح والخسارة</strong>
                <small>النتيجة وسببها والتوصية</small>
              </span>
            </button>
          ) : null}
          {canSeeProfit ? (
            <button className="home-nav-card" type="button" data-screen="audit.fixedCosts" onClick={() => setShowFixedCosts(true)}>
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
        // الاسم في الهيدر وكل الشاشات من الخادم، فيُعاد التحميل بعد تغييره.
        branch={cloudShop && isAdmin ? { name: user.branchName, onSave: (name) => renameCloudBranch(session, name).then(() => window.location.reload()) } : undefined}
        onBack={() => setShowRename(false)}
      />
    );
  }

  if (showLocations && canConfigureDevice) {
    return <BranchLocationsScreen session={session} context={settingsContext} onBack={() => setShowLocations(false)} />;
  }

  if (showOffers && isLead) {
    return <OffersScreen session={session} context={settingsContext} onBack={() => setShowOffers(false)} />;
  }

  if (showTargets && isLead) {
    return <SalesTargetsSettingsScreen session={session} context={settingsContext} onBack={() => setShowTargets(false)} />;
  }

  if (showMoneyPoints && canConfigureDrawer) {
    return <MoneyPointsScreen session={session} context={settingsContext} onBack={() => setShowMoneyPoints(false)} />;
  }

  if (showUiSettings) {
    return (
      <HomeShortcutsSettingsScreen
        shortcuts={allShortcuts}
        selected={shortcutIds}
        context={settingsContext}
        onChange={setShortcutIds}
        onBack={() => setShowUiSettings(false)}
      />
    );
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
            <button className="home-nav-card" type="button" data-screen="settings.ui" disabled={pending} onClick={() => setShowUiSettings(true)}>
              <span className="home-nav-icon" aria-hidden="true"><LayoutDashboard /></span>
              <span>
                <strong>تنظيم الواجهة</strong>
                <small>اختيار البطاقات التي تظهر في «اختصارات»</small>
              </span>
            </button>
            {canViewUsers ? (
              <button className="home-nav-card" type="button" data-screen="settings.users" disabled={pending} onClick={() => setShowUsers(true)}>
                <span className="home-nav-icon" aria-hidden="true"><Users /></span>
                <span><strong>إدارة المستخدمين</strong></span>
              </button>
            ) : null}
            {canConfigureDrawer ? (
              <button className="home-nav-card" type="button" data-screen="settings.denominations" disabled={pending} onClick={() => setShowDenominations(true)}>
                <span className="home-nav-icon" aria-hidden="true"><Coins /></span>
                <span><strong>فئات النقد</strong></span>
              </button>
            ) : null}
            {canConfigureDevice ? (
              <button className="home-nav-card" type="button" data-screen="settings.initialValues" disabled={pending} onClick={() => setShowDeviceSettings(true)}>
                <span className="home-nav-icon" aria-hidden="true"><Monitor /></span>
                <span><strong>القيم الأولية</strong></span>
              </button>
            ) : null}
            {canConfigureDevice ? (
              <button className="home-nav-card" type="button" data-screen="settings.rename" disabled={pending} onClick={() => setShowRename(true)}>
                <span className="home-nav-icon" aria-hidden="true"><PencilLine /></span>
                <span>
                  <strong>إعادة تسمية الجهاز</strong>
                  <small>{deviceTitle}</small>
                </span>
              </button>
            ) : null}
            {canConfigureDevice ? (
              <button className="home-nav-card" type="button" data-screen="settings.locations" disabled={pending} onClick={() => setShowLocations(true)}>
                <span className="home-nav-icon" aria-hidden="true"><MapPin /></span>
                <span>
                  <strong>تحديد المواقع</strong>
                  <small>موقع كل فرع على الخريطة</small>
                </span>
              </button>
            ) : null}
            {isLead && attendance.mine ? (
              <button className="home-nav-card" type="button" data-screen="settings.attendance" disabled={pending} onClick={() => setAttendanceView("settings")}>
                <span className="home-nav-icon" aria-hidden="true"><CalendarCog /></span>
                <span>
                  <strong>إعدادات الدوام</strong>
                  <small>التسجيل والتصحيح والموافقات</small>
                </span>
              </button>
            ) : null}
            {isManager ? (
              <button className="home-nav-card" type="button" data-screen="settings.tasks" disabled={pending} onClick={() => setTasksView("setup")}>
                <span className="home-nav-icon" aria-hidden="true"><ListTodo /></span>
                <span>
                  <strong>إعدادات المهمات والنماذج</strong>
                  <small>مهام الموظفين اليومية ومواعيدها</small>
                </span>
              </button>
            ) : null}
            {isLead ? (
              <button className="home-nav-card" type="button" data-screen="settings.targets" disabled={pending} onClick={() => setShowTargets(true)}>
                <span className="home-nav-icon" aria-hidden="true"><Target /></span>
                <span>
                  <strong>أهداف البائعين</strong>
                  <small>أهداف الشيفت والموظفين وفترتها</small>
                </span>
              </button>
            ) : null}
            {isLead ? (
              <button className="home-nav-card" type="button" data-screen="settings.offers" disabled={pending} onClick={() => setShowOffers(true)}>
                <span className="home-nav-icon" aria-hidden="true"><Gift /></span>
                <span>
                  <strong>العروض والحزم</strong>
                  <small>حزمة أصناف أو كمية بسعر خاص، وأداء كل عرض</small>
                </span>
              </button>
            ) : null}
            {canConfigureDrawer ? (
              <button className="home-nav-card" type="button" data-screen="settings.moneyPoints" disabled={pending} onClick={() => setShowMoneyPoints(true)}>
                <span className="home-nav-icon" aria-hidden="true"><HandCoins /></span>
                <span>
                  <strong>نقاط إرسال واستقبال المال</strong>
                  <small>تفعيل النقاط للإرسال والاستقبال</small>
                </span>
              </button>
            ) : null}
            {canManageStars ? (
              <button className="home-nav-card" type="button" data-screen="settings.stars" disabled={pending} onClick={() => setShowStars(true)}>
                <span className="home-nav-icon" aria-hidden="true"><Star /></span>
                <span><strong>نجوم الزبائن</strong></span>
              </button>
            ) : null}
            {canManageStars ? (
              <button className="home-nav-card" type="button" data-screen="settings.routing" disabled={pending} onClick={() => setShowRouting(true)}>
                <span className="home-nav-icon" aria-hidden="true"><UserCheck /></span>
                <span><strong>توجيه التحقق</strong></span>
              </button>
            ) : null}
            {canManageStars && smartMembership.enabled ? (
              <button className="home-nav-card" type="button" data-screen="settings.cardDesign" disabled={pending} onClick={() => setShowCardDesign(true)}>
                <span className="home-nav-icon" aria-hidden="true"><WalletCards /></span>
                <span><strong>تصميم بطاقة العضوية</strong></span>
              </button>
            ) : null}
            {isAdmin ? (
              <button className="home-nav-card" type="button" data-screen="settings.operationLog" disabled={pending} onClick={() => setShowOperationLog(true)}>
                <span className="home-nav-icon" aria-hidden="true"><ScrollText /></span>
                <span><strong>سجل الترحيل</strong></span>
              </button>
            ) : null}
            {isAdmin && !session.follower ? (
              <button className="home-nav-card" type="button" data-screen="settings.central" disabled={pending} onClick={() => setShowCentral(true)}>
                <span className="home-nav-icon" aria-hidden="true"><Link2 /></span>
                <span><strong>الربط المركزي</strong></span>
              </button>
            ) : null}
            {isAdmin ? (
              <button className="home-nav-card" type="button" data-screen="settings.license" disabled={pending} onClick={() => setShowLicense(true)}>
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
    <section className={`card home-menu${activeShortcuts.length ? " has-shortcuts" : ""}`} data-idle-screen={pending ? undefined : "home"}>
      <HomeBar />
      {/* الهاتف: إنذار الأصناف السرية وشارة الشكاوى هنا لا في الهيدر (طلب المالك 19 ديسمبر: الهيدر يبقى كما كان). */}
      {isPhoneUi() ? (
        <div className="home-phone-alerts">
          <SecretItemsAlarm session={session} />
          <ComplaintsBadge session={session} />
        </div>
      ) : null}
      {dailyTasks.mine ? <TaskReminderBar mine={dailyTasks.mine} owner={user.userId} onOpen={() => setTasksView("mine")} /> : null}
      {leadAlerts ? <LeadAlertBar alerts={leadAlerts} owner={user.userId} onOpen={() => setTasksView("follow")} /> : null}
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
          <button className="home-nav-card home-nav-primary" type="button" data-screen="home.inventory" onClick={onInventory}>
            <span className="home-nav-icon" aria-hidden="true"><ClipboardCheck /></span>
            <span>
              <strong>الجرد</strong>
              <small>جرد الأصناف والنواقص</small>
            </span>
          </button>
        ) : null}
        {/* «دوامي» لكل المستخدمين، بعد «الجرد» مباشرة على الموبايل. */}
        <AttendanceCard attendance={attendance} onLog={() => setAttendanceView("log")} />
        {dailyTasks.mine ? <DailyTasksCard mine={dailyTasks.mine} onOpen={() => setTasksView("mine")} /> : null}
        {myPay.summary?.shown ? (
          <button className="home-nav-card" type="button" data-screen="home.myPay" onClick={() => setPayView("mine")}>
            <span className="home-nav-icon" aria-hidden="true"><ReceiptText /></span>
            <span>
              <strong>مستحقاتي</strong>
              <small>{myPay.summary.pending ? `سندات تنتظر توقيعك: ${myPay.summary.pending}` : "أجري وقسائمي ودفعاتي"}</small>
            </span>
          </button>
        ) : null}
        {canViewItems ? (
          <button className="home-nav-card" type="button" data-screen="home.pos" onClick={() => openPos()}>
            <span className="home-nav-icon" aria-hidden="true"><ShoppingCart /></span>
            <span><strong>نقطة البيع</strong></span>
          </button>
        ) : null}
        {/* «الجرار» (طلب المالك 27 ديسمبر 2026): بطاقات زر «الجرار» في شاشة البيع نفسها، وبعد الإغلاق يعود للرئيسية. */}
        {canViewItems ? (
          <button className="home-nav-card" type="button" data-screen="pos.drawer" onClick={() => openPos("drawer")}>
            <span className="home-nav-icon" aria-hidden="true"><Banknote /></span>
            <span>
              <strong>الجرار</strong>
              <small>{drawerCardHint}</small>
            </span>
          </button>
        ) : null}
        {canViewItems ? (
          <button className="home-nav-card" type="button" data-screen="home.items" onClick={() => setShowItems(true)}>
            <span className="home-nav-icon" aria-hidden="true"><Package /></span>
            <span><strong>الأصناف</strong></span>
          </button>
        ) : null}
        {/* الموبايل: بطاقة عضوية الموظف نفسه (التي أنشأها بمسح رمز المحل) تفتح من داخل التطبيق ببصمته. */}
        {onInventory && smartMembership.enabled ? (
          <button className="home-nav-card" type="button" onClick={() => window.location.assign(membershipCardFromApp)}>
            <span className="home-nav-icon" aria-hidden="true"><IdCard /></span>
            <span>
              <strong>العضوية</strong>
              <small>بطاقة عضويتي</small>
            </span>
          </button>
        ) : null}
        {canReviewDrawer ? (
          <button className="home-nav-card" type="button" data-screen="home.audit" onClick={() => setShowAudit(true)}>
            <span className="home-nav-icon" aria-hidden="true"><ShieldCheck /></span>
            <span>
              <strong>التدقيق والمراجعة</strong>
              <small>المبيعات والأخطاء والجرد والنفقات والميزانيات والتدقيق المالي</small>
            </span>
          </button>
        ) : null}
        {canManagePurchases ? (
          <button className="home-nav-card" type="button" data-screen="home.purchases" onClick={() => openPurchases("menu")}>
            <span className="home-nav-icon" aria-hidden="true"><Truck /></span>
            <span>
              <strong>الفواتير والتجار</strong>
              <small>فواتير الشراء ورصيد التجار</small>
            </span>
          </button>
        ) : null}
        {canManageTransfers ? (
          <button className="home-nav-card" type="button" data-screen="home.transfers" onClick={() => openTransfers("menu")}>
            <span className="home-nav-icon" aria-hidden="true"><ArrowLeftRight /></span>
            <span>
              <strong>تحويل بضاعة</strong>
              <small>التحويل بين الفروع والمستودع</small>
            </span>
          </button>
        ) : null}
        {canOpenCustomers ? (
          <button className="home-nav-card" type="button" data-screen="home.customers" onClick={() => openCustomers("menu")}>
            <span className="home-nav-icon" aria-hidden="true"><UsersRound /></span>
            <span>
              <strong>الزبائن</strong>
              <small>إدارة الزبائن والحسابات</small>
            </span>
          </button>
        ) : null}
        {dailyTasks.running && isLead ? (
          <button className="home-nav-card" type="button" data-screen="home.tasksFollow" onClick={() => setTasksView("follow")}>
            <span className="home-nav-icon" aria-hidden="true"><ListChecks /></span>
            <span>
              <strong>متابعة المهمات</strong>
              <small>المنجز والمتأخر وما تعذر</small>
            </span>
          </button>
        ) : null}
        {canViewPayroll ? (
          <button className="home-nav-card" type="button" data-screen="home.payroll" onClick={() => setPayView("manage")}>
            <span className="home-nav-icon" aria-hidden="true"><HandCoins /></span>
            <span>
              <strong>الرواتب والمستحقات</strong>
              <small>الاعتماد والدفع والقسائم والتوقيعات</small>
            </span>
          </button>
        ) : null}
        {managesAttendance ? (
          <button className="home-nav-card" type="button" data-screen="home.attendanceManage" onClick={() => setAttendanceView("manage")}>
            <span className="home-nav-icon" aria-hidden="true"><CalendarCog /></span>
            <span>
              <strong>إدارة الدوام</strong>
              <small>{attendanceAlerts ? `تنبيهات تحتاج نظرك: ${attendanceAlerts}` : "الحضور والطلبات والتقارير"}</small>
            </span>
          </button>
        ) : null}
        {isLead ? (
          <button className="home-nav-card" type="button" data-screen="home.complaints" onClick={() => setShowComplaints(true)}>
            <span className="home-nav-icon" aria-hidden="true"><MessageSquareWarning /></span>
            <span>
              <strong>شكاوى الزبائن</strong>
              <small>ملاحظات الجودة والسعر والإجراء</small>
            </span>
          </button>
        ) : null}
        {canManageCustomers && !cloudShop ? (
          <button className="home-nav-card" type="button" data-screen="home.whatsapp" onClick={() => setShowWhatsApp(true)}>
            <span className="home-nav-icon" aria-hidden="true"><MessageCircle /></span>
            <span>
              <strong>رسائل واتساب</strong>
              <small>ما يصل رقم واتساب من رسائل</small>
            </span>
          </button>
        ) : null}
        {isManager ? (
          <button className="home-nav-card" type="button" data-screen="home.ai" onClick={() => setShowAi(true)}>
            <span className="home-nav-icon" aria-hidden="true"><Sparkles /></span>
            <span>
              <strong>{isAdmin ? "جعفر" : "الذكاء الاصطناعي"}</strong>
              <small>{!isAdmin ? "اسأل عن بياناتك" : jaafar.waiting > 0 ? `طلبات تنتظر موافقتك: ${jaafar.waiting}` : "اسأله عن المحلات والموظفين"}</small>
            </span>
          </button>
        ) : null}
        {jaafar.allowed && !isAdmin ? (
          <button className="home-nav-card" type="button" data-screen="home.jaafar" onClick={() => setShowJaafar(true)}>
            <span className="home-nav-icon" aria-hidden="true"><Sparkles /></span>
            <span>
              <strong>جعفر</strong>
              <small>اسأله عن فرعك ومهامك</small>
            </span>
          </button>
        ) : null}
        {canOpenSettings ? (
          <button className="home-nav-card" type="button" data-screen="home.settings" onClick={() => setShowSettings((open) => !open)}>
            <span className="home-nav-icon" aria-hidden="true"><Settings /></span>
            <span><strong>الإعدادات</strong></span>
          </button>
        ) : null}
      </div>
      <HomeShortcutsDock shortcuts={activeShortcuts} onEdit={canOpenSettings ? () => setShowUiSettings(true) : undefined} />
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
