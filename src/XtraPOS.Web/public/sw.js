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

// صفحة التطبيق: من الشبكة دائماً (أحدث إصدار)، ومن المحفوظ فقط إن انقطعت الشبكة.
async function app(request) {
  try {
    const response = await fetch(request);
    if (response.ok && (response.headers.get("content-type") || "").includes("text/html")) {
      await remember(appShell, response.clone());
    }
    return response;
  } catch (error) {
    const copy = await appSaved(appShell);
    if (copy) return copy;
    throw error;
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
    event.respondWith(app(request));
  } else if (url.pathname.startsWith("/assets/") || url.pathname.startsWith("/icons/")) {
    event.respondWith(asset(request));
  }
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
