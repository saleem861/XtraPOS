import { lazy, Suspense, useEffect, useState } from "react";
import { NewWindowMenu } from "./components/OpenInNewWindow";
import { traceUi } from "./diagnostics/trace";
import App from "./App";
import { AutoUpdate } from "./components/AutoUpdate";
import { MembershipDisplayPage } from "./components/MembershipDisplayPage";
import { CustomerDisplayPage } from "./components/CustomerDisplayPage";
import { customerDisplayPath } from "./customerDisplay/customerDisplay";
import { MembershipCardPage } from "./components/MembershipCardPage";
import { MyLogPage } from "./components/MyLogPage";
import { MembershipReadyPage } from "./components/MembershipReadyPage";
import { MembershipPhonePage } from "./components/MembershipPhonePage";
import { PasskeyPhonePage } from "./components/PasskeyPhonePage";
import { isSetupPreviewEnabled } from "./setup/setupPreview";
import { opensCustomerCard } from "./membership/customerApp";
import { androidStart } from "./membership/androidApp";
import { AndroidMemberPage } from "./components/AndroidMemberPage";
import { cloudStartUrl } from "./api/cloud";

const CloudStartPage = lazy(() => import("./components/CloudStartPage").then((module) => ({ default: module.CloudStartPage })));
const VendorApp = lazy(() => import("./components/VendorApp").then((module) => ({ default: module.VendorApp })));

const SetupPreview = import.meta.env.DEV
  ? lazy(() => import("./components/SetupPreview").then((module) => ({ default: module.SetupPreview })))
  : null;

export function ApplicationRoot({
  development,
  pathname,
  onNavigate,
}: {
  development: boolean;
  pathname: string;
  onNavigate?: (url: string) => void;
}) {
  // مرة عند الفتح: ربط الجهاز يزيل رمزه من العنوان، فلا يتغير القرار بعده.
  const [android] = useState(() => androidStart(pathname));
  useEffect(() => {
    if (!pathname.startsWith("/setup-preview")) traceUi("page", "open", pathname);
    const onClick = (event: MouseEvent) => {
      const target = event.target instanceof Element ? event.target.closest("button, a") : null;
      if (!target) return;
      traceUi("click", target.tagName.toLowerCase(), (target.textContent ?? "").replace(/\s+/g, " ").trim().slice(0, 80));
    };
    document.addEventListener("click", onClick);
    return () => document.removeEventListener("click", onClick);
  }, [pathname]);

  if (pathname === "/vendor" || pathname === "/vendor/") {
    return (
      <Suspense fallback={null}>
        <VendorApp />
      </Suspense>
    );
  }

  if (pathname === cloudStartUrl || pathname === `${cloudStartUrl}/`) {
    return (
      <Suspense fallback={null}>
        <CloudStartPage />
      </Suspense>
    );
  }

  // أيقونة مثبتة في هاتف زبون تبدأ من «/»: تفتح بطاقته لا شاشة إعداد الجهاز.
  if (android === "member") return <AndroidMemberPage />;
  if (android === null && opensCustomerCard(pathname, window.location.search)) {
    window.history.replaceState(null, "", "/membership/card");
    return <MembershipCardPage pathname="/membership/card" />;
  }

  if (pathname === "/myLog") {
    return <MyLogPage />;
  }

  // قرار المالك 19 ديسمبر 2026: العضوية بالبطاقة فقط. رمز قديم لصفحة حساب Google/Apple يفتح صفحة البطاقة.
  if (pathname.startsWith("/membership/card/") || pathname === "/membership/card" || pathname.startsWith("/membership/counter/") || pathname.startsWith("/membership/enroll/")) {
    return <MembershipCardPage pathname={pathname} />;
  }

  if (pathname.startsWith("/membership/verify/")) {
    return <MembershipPhonePage pathname={pathname} />;
  }

  if (pathname === customerDisplayPath) {
    return <CustomerDisplayPage />;
  }

  if (pathname === "/membership/display" || pathname === "/membership/ready") {
    return pathname === "/membership/display"
      ? <MembershipDisplayPage counterId={new URLSearchParams(window.location.search).get("counter") ?? undefined} />
      : <MembershipReadyPage />;
  }

  if (pathname.startsWith("/passkey/enroll/") || pathname.startsWith("/passkey/verify/")) {
    return <PasskeyPhonePage pathname={pathname} />;
  }

  if (import.meta.env.DEV && SetupPreview && isSetupPreviewEnabled(development, pathname)) {
    return (
      <Suspense fallback={null}>
        <SetupPreview />
      </Suspense>
    );
  }

  return (
    <>
      <App onNavigate={onNavigate} />
      <NewWindowMenu />
      <AutoUpdate />
    </>
  );
}
