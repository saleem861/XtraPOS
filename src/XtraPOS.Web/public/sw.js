// «البطاقة بلا إنترنت» (19 ديسمبر 2026): صفحة بطاقة العضوية وملفاتها تُحفظ في الهاتف حين تُفتح والإنترنت متاح
// (offlineCard.ts → cacheCardShell)، وهنا تُقدَّم منه حين تنقطع الشبكة. باقي الموقع يمر كما هو.
const cardCache = "vellpos-card-v1";
const cardPage = "/membership/card";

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

// ملفات /assets أسماؤها تتغير مع كل إصدار، فالمحفوظ منها صالح دائماً.
async function asset(request) {
  return (await saved(new URL(request.url).pathname)) ?? fetch(request);
}

self.addEventListener("fetch", (event) => {
  const request = event.request;
  if (request.method !== "GET") return;
  const url = new URL(request.url);
  if (url.origin !== self.location.origin) return;
  if (request.mode === "navigate" && (url.pathname === cardPage || url.pathname.startsWith(cardPage + "/"))) {
    event.respondWith(page(request));
  } else if (url.pathname.startsWith("/assets/") || url.pathname.startsWith("/icons/")) {
    event.respondWith(asset(request));
  }
});
