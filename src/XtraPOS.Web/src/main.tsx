import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { ApplicationRoot } from "./ApplicationRoot.tsx";
import { IdbDebugPanel } from "./components/IdbDebugPanel.tsx";
import { registerServiceWorker } from "./pwa/registerServiceWorker.ts";
// خط Cairo من داخل البرنامج: بلا إنترنت كان الخط يُطلب من Google فتتأخر الصفحة أو تظهر بخط آخر.
import "@fontsource/cairo/600.css";
import "@fontsource/cairo/700.css";
import "@fontsource/cairo/800.css";
import "./styles/app.css";
import "./styles/phone.css";
import { markPhoneUi } from "./centralHost/mobile";

markPhoneUi();

registerServiceWorker();

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <ApplicationRoot development={import.meta.env.DEV} pathname={window.location.pathname} />
    <IdbDebugPanel />
  </StrictMode>,
);
