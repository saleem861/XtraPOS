// «رفع المحفوظ في الخلفية» (21 ديسمبر 2026): عامل الخدمة يرسل طابور العمليات المحفوظة دون اتصال
// (src/offline/outbox.ts) للمركز فور عودة الشبكة، ولو أُغلقت شاشة البرنامج، ما دام المتصفح يعمل.
// نفس قواعد الصفحة: بالترتيب، واحدة تلو الأخرى، والمعرّف الثابت يُرسل للخادم فلا تتكرر العملية،
// والتوقف عند أول ما لم يصل، وما يرفضه المركز بسبب واضح يبقى للمراجعة. القفل «vellpos-outbox» مشترك مع الصفحة.
(function (scope) {
  const DATABASE = "vellpos-offline";
  const DEVICE_KEY = "background:device";
  const GRANT_KEY = "background:grant";
  const LOCK_NAME = "vellpos-outbox";
  const CHANGED_MESSAGE = "vellpos-outbox-changed";

  // ---------------------------------------------------------------- التخزين (IndexedDB نفسه الذي تكتبه الصفحة)
  function idbRequest(request) {
    return new Promise((resolve, reject) => {
      request.onsuccess = () => resolve(request.result);
      request.onerror = () => reject(request.error);
    });
  }

  function indexedDbStore(factory) {
    return {
      async open() {
        // دون رقم إصدار: يفتح القاعدة كما أنشأتها الصفحة. إن لم توجد بعد فلا شيء يُرسل.
        const opening = factory.open(DATABASE);
        opening.onupgradeneeded = () => {
          // لم تُنشأ القاعدة بعد: تُترك فارغة لتنشئ الصفحة أقسامها عند فتحها.
        };
        const database = await idbRequest(opening);
        const has = (area) => database.objectStoreNames.contains(area);
        const read = (area, action) => idbRequest(action(database.transaction(area, "readonly").objectStore(area)));
        const write = (area, action) =>
          new Promise((resolve, reject) => {
            const transaction = database.transaction(area, "readwrite");
            action(transaction.objectStore(area));
            transaction.oncomplete = () => resolve();
            transaction.onerror = () => reject(transaction.error);
            transaction.onabort = () => reject(transaction.error);
          });
        return {
          ready: has("meta") && has("outbox"),
          get: (area, key) => (has(area) ? read(area, (store) => store.get(key)) : Promise.resolve(undefined)),
          all: (area) => (has(area) ? read(area, (store) => store.getAll()) : Promise.resolve([])),
          put: (area, key, value) => (has(area) ? write(area, (store) => store.put(value, key)) : Promise.resolve()),
          delete: (area, key) => (has(area) ? write(area, (store) => store.delete(key)) : Promise.resolve()),
          close: () => database.close(),
        };
      },
    };
  }

  // ---------------------------------------------------------------- طلب كل نوع (مثل المرسِلات في الصفحة)
  function requestFor(entry) {
    const payload = entry.payload || {};
    switch (entry.kind) {
      case "sale":
        return { url: "/api/pos/checkout", body: payload.body, json: true };
      case "customer":
        return { url: "/api/customers", body: JSON.stringify(Object.assign({}, payload.body, { offlineCustomerId: payload.customerId })), json: true };
      case "customer-membership-exception":
        return { url: "/api/customers/" + encodeURIComponent(payload.customerId) + "/membership/exception" };
      case "transfer-receive":
        return { url: "/api/transfers/" + encodeURIComponent(payload.transferId) + "/receive", body: JSON.stringify({ lines: payload.lines }), json: true };
      case "transfer-send":
        return { url: "/api/transfers/" + encodeURIComponent(payload.transferId) + "/offline-send", body: JSON.stringify(payload.request), json: true };
      default:
        return null;
    }
  }

  async function afterSent(entry, response, store, device) {
    const payload = entry.payload || {};
    if (entry.kind === "sale") {
      const body = await response.json().catch(() => ({}));
      if (body && body.saleNumber) {
        const key = "saleNumber:" + device.deviceId;
        const current = (await store.get("meta", key)) || 0;
        if (body.saleNumber + 1 > current) await store.put("meta", key, body.saleNumber + 1);
      }
    } else if (entry.kind === "customer") {
      const saved = await store.get("customers", payload.customerId);
      if (saved) await store.put("customers", payload.customerId, Object.assign({}, saved, { pendingUpload: false }));
    } else if (entry.kind === "transfer-receive" || entry.kind === "transfer-send") {
      const detail = await response.json().catch(() => undefined);
      if (detail !== undefined) await store.put("meta", "transfers:detail:" + payload.transferId, detail).catch(() => undefined);
    }
  }

  const FALLBACK = {
    sale: "رفض المركز الفاتورة",
    customer: "رفض المركز الزبون",
    "customer-membership-exception": "تعذر تسجيل تخطي العضوية.",
    "transfer-receive": "رفض المركز تأكيد الاستلام.",
    "transfer-send": "رفض المركز تثبيت التحويل.",
  };

  // ---------------------------------------------------------------- الإرسال
  function createOutboxUploader(options) {
    const opts = options || {};
    const storage = opts.storage || indexedDbStore(scope.indexedDB);
    const send = opts.fetch || timedFetch;
    const locks = opts.locks === undefined ? (scope.navigator && scope.navigator.locks) || null : opts.locks;
    const now = opts.now || (() => Date.now());
    const wait = opts.wait || ((ms) => new Promise((resolve) => setTimeout(resolve, ms)));
    const notify = opts.notify || defaultNotify;

    async function flushOnce() {
      const store = await storage.open();
      try {
        if (!store.ready) return { sent: 0, rejected: 0, remaining: 0, stop: null };
        const device = await store.get("meta", DEVICE_KEY);
        const all = (await store.all("outbox")) || [];
        const pending = all
          .filter((entry) => entry && entry.status === "pending")
          .sort((a, b) => (a.seq || 0) - (b.seq || 0) || String(a.createdAt).localeCompare(String(b.createdAt)) || String(a.id).localeCompare(String(b.id)));
        if (pending.length === 0) return { sent: 0, rejected: 0, remaining: 0, stop: null };
        if (!device || !device.deviceId || !device.deviceToken) return { sent: 0, rejected: 0, remaining: pending.length, stop: "auth" };
        const grant = await store.get("meta", GRANT_KEY);
        const headers = { "X-Device-Id": device.deviceId, "X-Device-Token": device.deviceToken, "X-Device-Kind": "Follower", "X-XtraPOS-Background": "1" };
        if (grant && grant.grant && Date.parse(grant.expiresAt) > now()) headers["X-Offline-Upload-Grant"] = grant.grant;

        let sent = 0;
        let rejected = 0;
        let stop = null;
        for (const entry of pending) {
          const request = requestFor(entry);
          // نوع لا يعرفه العامل: تبقى هي وما بعدها لتُرسلها الصفحة، حفاظاً على الترتيب.
          if (!request) { stop = "unknown"; break; }
          let outcome;
          let reason;
          let response;
          try {
            response = await send(request.url, {
              method: "POST",
              credentials: "include",
              headers: request.json ? Object.assign({ "Content-Type": "application/json" }, headers) : headers,
              body: request.body,
            });
          } catch (error) {
            outcome = "network";
            reason = "المركز غير متاح الآن.";
          }
          if (response) {
            if (response.ok) {
              await afterSent(entry, response, store, device).catch(() => undefined);
              await store.delete("outbox", entry.id);
              sent += 1;
              continue;
            }
            const body = await response.clone().json().catch(() => ({}));
            if (response.status === 401) {
              outcome = "auth";
              reason = "سجّل الدخول متصلاً لإرسال البيانات المحفوظة.";
            } else if (response.status >= 500 || response.status === 408 || response.status === 429) {
              outcome = "network";
              reason = (body && body.message) || "المركز غير متاح الآن.";
            } else {
              outcome = "rejected";
              reason = (body && body.message) || (FALLBACK[entry.kind] || "رفض المركز العملية") + (entry.kind === "sale" || entry.kind === "customer" ? " (" + response.status + ")." : "");
            }
          }
          const next = Object.assign({}, entry, { attempts: (entry.attempts || 0) + 1, status: outcome === "rejected" ? "rejected" : "pending", lastError: reason });
          await store.put("outbox", entry.id, next);
          if (outcome === "rejected") { rejected += 1; continue; }
          stop = outcome;
          break;
        }
        const left = ((await store.all("outbox")) || []).filter((entry) => entry && entry.status === "pending").length;
        return { sent, rejected, remaining: left, stop };
      } finally {
        store.close && store.close();
      }
    }

    function withLock(action) {
      return locks && locks.request ? locks.request(LOCK_NAME, action) : action();
    }

    /** يرسل الطابور مرة واحدة تحت القفل، ويبلّغ الصفحات المفتوحة إن تغيّر شيء. */
    async function flush() {
      const result = await withLock(flushOnce);
      if (result.sent > 0 || result.rejected > 0) await notify().catch(() => undefined);
      return result;
    }

    /**
     * حدث «sync»: محاولات داخل الحدث نفسه كل 30 ثانية (نحو دقيقة ونصف، داخل حد المتصفح 3 دقائق) (الإنترنت قد ينقطع والشبكة المحلية متصلة)،
     * ثم يُعاد الحدث بتأجيل المتصفح. في آخر فرصة يُسجَّل من جديد فتستمر المحاولة ما دام المتصفح يعمل.
     * إذن الرفع المنتهي أو غيابه (auth) لا يُعاد: ينتظر دخولاً متصلاً.
     */
    async function handleSync(lastChance, register) {
      let result = await flush();
      for (let attempt = 0; attempt < 3 && result.stop === "network"; attempt += 1) {
        await wait(30_000);
        result = await flush();
      }
      if (result.stop !== "network") return result;
      if (lastChance) {
        if (register) await register().catch(() => undefined);
        return result;
      }
      throw new Error("المركز غير متاح بعد، يعيد المتصفح المحاولة.");
    }

    return { flush, handleSync };
  }

  // طلب لا يرد خلال 15 ثانية يُعدّ انقطاعاً (حدث المزامنة محدود بثلاث دقائق).
  async function timedFetch(url, init) {
    const controller = new AbortController();
    const timer = setTimeout(() => controller.abort(), 15_000);
    try {
      return await scope.fetch(url, Object.assign({}, init, { signal: controller.signal }));
    } finally {
      clearTimeout(timer);
    }
  }

  async function defaultNotify() {
    const windows = await scope.clients.matchAll({ type: "window", includeUncontrolled: true });
    for (const client of windows) client.postMessage({ type: CHANGED_MESSAGE });
  }

  scope.VellposOutbox = { createOutboxUploader, requestFor };
})(self);
