// «البطاقة بلا إنترنت» (19 ديسمبر 2026): صفحة بطاقة العضوية وملفاتها تُحفظ في الهاتف حين تُفتح والإنترنت متاح
// (offlineCard.ts → cacheCardShell)، وهنا تُقدَّم منه حين تنقطع الشبكة. باقي الموقع يمر كما هو.
const cardCache = "vellpos-card-v1";
const cardPage = "/membership/card";

// «الجهاز التابع بلا اتصال» (21 ديسمبر 2026): صفحة التطبيق وملفاتها تُحفظ كلما فُتحت والشبكة متاحة،
// وتُقدَّم من المحفوظ حين تنقطع، فيفتح البرنامج ويعمل من البيانات المحفوظة على الجهاز.
const appCache = "vellpos-app-v1";
const appShell = "/__app-shell";
const maxAppEntries = 300;

self.addEventListener("install", (event) => {
  event.waitUntil(self.skipWaiting());
});

self.addEventListener("activate", (event) => {
  event.waitUntil(self.clients.claim());
});

async function saved(key) {
  try {
    const cache = await caches.open(cardCache);
    return await cache.match(key);
  } catch {
    return undefined;
  }
}

// الصفحة: من الشبكة أولاً (أحدث إصدار)، ومن المحفوظ إن انقطعت أو تأخرت أكثر من 4 ثوانٍ.
async function page(request) {
  const copy = await saved(cardPage);
  if (!copy) return fetch(request);
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), 4000);
  try {
    const response = await fetch(request, { signal: controller.signal });
    return response.ok ? response : copy;
  } catch {
    return copy;
  } finally {
    clearTimeout(timer);
  }
}

async function appSaved(key) {
  try {
    const cache = await caches.open(appCache);
    return await cache.match(key);
  } catch {
    return undefined;
  }
}

async function remember(key, response) {
  try {
    const cache = await caches.open(appCache);
    await cache.put(key, response);
    const keys = await cache.keys();
    // الأقدم أولاً: يبقى آخر 300 ملف (إصدارات قليلة سابقة).
    for (const old of keys.slice(0, Math.max(0, keys.length - maxAppEntries))) await cache.delete(old);
  } catch {
    // التخزين ممتلئ أو غير متاح: يعمل التطبيق كما كان.
  }
}

const appTimeoutMs = 4000;

/** ملف من ملفات الإصدار محفوظ فعلاً (يُنزَّل إن لم يكن)؛ وإلا خطأ. */
async function ensureAsset(path) {
  if ((await saved(path)) ?? (await appSaved(path))) return;
  const response = await fetch(path);
  if (!response.ok) throw new Error(`asset ${response.status}`);
  await remember(path, response);
  if (!(await appSaved(path))) throw new Error("asset not saved");
}

// الصفحة لا تحل محل المحفوظة إلا بعد أن تُحفظ كل ملفاتها: انقطاع أثناء تحديث الإصدار يُبقي السابق كاملاً.
async function saveShell(response) {
  if (!response.ok || !(response.headers.get("content-type") || "").includes("text/html")) return false;
  const shell = response.clone();
  const html = await response.text();
  const files = [...new Set(html.match(/\/assets\/[^"'\s<>)]+/g) ?? [])];
  // صفحات أخرى على الموقع (فاتورة مشتركة مثلاً) ليست صفحة التطبيق.
  if (!html.includes('id="root"') || files.length === 0) return false;
  for (const file of files) await ensureAsset(file);
  await remember(appShell, shell);
  return true;
}

// صفحة التطبيق: من الشبكة (أحدث إصدار)، ومن المحفوظ إن انقطعت أو كان الموقع متوقفاً،
// أو لم يرد خلال 4 ثوانٍ (شبكة هاتف ضعيفة أو Wi-Fi بلا إنترنت).
async function app(event) {
  const controller = new AbortController();
  const network = fetch(event.request, { signal: controller.signal });
  const copy = await appSaved(appShell);
  if (!copy) return network;
  let timer;
  const late = new Promise((resolve) => { timer = setTimeout(() => resolve(null), appTimeoutMs); });
  try {
    const response = await Promise.race([network, late]);
    return response && ![502, 503, 504].includes(response.status) ? response : copy;
  } catch {
    return copy;
  } finally {
    clearTimeout(timer);
    // طلب بلا رد يُلغى بعد قليل حتى لا يحبس طلبات البرنامج؛ أما ما وصل رده فيُقرأ كاملاً.
    const drop = setTimeout(() => controller.abort(), 6000);
    network.then(() => clearTimeout(drop), () => clearTimeout(drop));
  }
}

// ملفات /assets أسماؤها تتغير مع كل إصدار، فالمحفوظ منها صالح دائماً.
async function asset(request) {
  const key = new URL(request.url).pathname;
  const copy = (await saved(key)) ?? (await appSaved(key));
  if (copy) return copy;
  const response = await fetch(request);
  if (response.ok) await remember(key, response.clone());
  return response;
}

self.addEventListener("fetch", (event) => {
  const request = event.request;
  if (request.method !== "GET") return;
  const url = new URL(request.url);
  if (url.origin !== self.location.origin) return;
  if (request.mode === "navigate" && (url.pathname === cardPage || url.pathname.startsWith(cardPage + "/"))) {
    event.respondWith(page(request));
  } else if (request.mode === "navigate" && !url.pathname.startsWith("/api/") && !url.pathname.startsWith("/downloads/")) {
    const answer = app(event);
    event.respondWith(answer);
    // تُحفظ نسخة الصفحة مع كل ملفاتها بعد تقديمها، فلا تنتظرها الشاشة.
    event.waitUntil(answer.then((response) => saveShell(response.clone())).catch(() => undefined));
  } else if (url.pathname.startsWith("/assets/") || url.pathname.startsWith("/icons/")) {
    event.respondWith(asset(request));
  }
});

// أول فتح على جهاز جديد يجري قبل أن يعمل هذا العامل، فلا تمر الصفحة وملفاتها به: الجهاز التابع يطلب حفظها صراحةً
// (src/offline/deviceReady.ts)، فيفتح دون اتصال من المرة الأولى.
self.addEventListener("message", (event) => {
  if (event.data?.type !== "vellpos-save-app") return;
  const files = (Array.isArray(event.data.files) ? event.data.files : []).filter((file) => typeof file === "string" && /^\/(assets|icons)\//.test(file));
  event.waitUntil((async () => {
    let ok = false;
    try {
      ok = await saveShell(await fetch("/", { cache: "no-cache" }));
      for (const file of files) await ensureAsset(file).catch(() => undefined);
    } catch {
      ok = false;
    }
    event.ports?.[0]?.postMessage({ ok });
  })());
});

// «رفع المحفوظ في الخلفية» (21 ديسمبر 2026): الفواتير والعمليات المحفوظة دون اتصال تُرسل من هنا فور عودة الشبكة،
// ولو أُغلقت شاشة البرنامج، ما دام المتصفح يعمل (Chrome/Edge: Background Sync). المنطق في sw-outbox.js.
// إن تعذر تحميل الملف لا يتعطل باقي العامل (حفظ الصفحة والبطاقة)؛ ترسل الصفحة الطابور حين تُفتح.
let outboxUploader = null;
try {
  importScripts("/sw-outbox.js");
  outboxUploader = self.VellposOutbox.createOutboxUploader();
} catch {
  outboxUploader = null;
}

self.addEventListener("sync", (event) => {
  if (event.tag !== "vellpos-outbox" || !outboxUploader) return;
  event.waitUntil(outboxUploader.handleSync(event.lastChance, () => self.registration.sync.register("vellpos-outbox")));
});

self.addEventListener("periodicsync", (event) => {
  if (event.tag !== "vellpos-outbox-periodic" || !outboxUploader) return;
  event.waitUntil(outboxUploader.flush().catch(() => undefined));
});

// «سجّل حضورك» على جوال الموظف (29 ديسمبر 2026): إشعار بنغمة إشعارات الجوال، والضغط عليه يفتح البرنامج على البصمة
// (src/attendance/punchNow.ts). الأحدث يحل محل السابق، ويرن من جديد.
self.addEventListener("push", (event) => {
  let message = {};
  try {
    message = event.data?.json() ?? {};
  } catch {
    message = {};
  }
  event.waitUntil(self.registration.showNotification(message.title || "سجّل حضورك", {
    body: message.body || "اضغط لتسجيل حضورك الآن.",
    tag: "vellpos-attendance",
    renotify: true,
    requireInteraction: true,
    silent: false,
    vibrate: [400, 200, 400, 200, 400],
    icon: "/icons/icon-192.png",
    dir: "rtl",
    lang: "ar",
  }));
});

self.addEventListener("notificationclick", (event) => {
  if (event.notification.tag !== "vellpos-attendance") return;
  event.notification.close();
  event.waitUntil((async () => {
    const pages = await self.clients.matchAll({ type: "window", includeUncontrolled: true });
    // صفحة البرنامج فقط، لا بطاقة عضوية مفتوحة على الجوال نفسه.
    const page = pages.find((client) => new URL(client.url).pathname === "/");
    if (!page) return self.clients.openWindow("/?punch=1");
    page.postMessage({ type: "vellpos-punch" });
    return page.focus();
  })());
});
