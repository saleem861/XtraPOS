// نشاط الانتظار العام: طلبات /api التي بدأت بعد تفاعل المستخدم بقليل (فتح شاشة، حفظ، بحث)
// تُعدّ «انتظاراً يراه المستخدم». الطلبات الخلفية الدورية لا تُعدّ، فلا يومض المؤشر وحده.
// قاعدة المالك (28 ديسمبر 2026): لكل ضغطة انتظار واحد. متى صارت الشاشة جاهزة انتهى انتظار الضغطة،
// وما يُقرأ بعدها (شارات، مؤشرات، إعدادات) يكمل بصمت. الحفظ وحده يبقى ظاهراً حتى يكتمل.
type Listener = () => void;

const INTERACTION_WINDOW_MS = 1500;
let lastInteraction = 0;
let localWaits = 0;
let localWaitsSince = 0;
let writes = 0;
/** آخر ضغطة تفتح انتظاراً (لا كتابة حرف ولا وضع المؤشر في حقل)، وهل انتهى انتظارها. */
let tapAt = Number.NEGATIVE_INFINITY;
let settled = true;
let settleTimer = 0;
/** انتهى طلب وننتظر لحظة: هل يتبعه طلب من الضغطة نفسها؟ */
let bridging = false;
/** بعد آخر طلب بهذه المهلة دون طلب جديد: انتهى انتظار الضغطة. تكفي لحفظ تتبعه قراءة. */
const SETTLE_MS = 200;
const TAP_START_MS = 600;
interface UserWait { tapAt: number; write: boolean }
const userWaits = new Set<UserWait>();
let backgroundDepth = 0;
const listeners = new Set<Listener>();

function emit() {
  for (const listener of listeners) listener();
}

export function subscribeWaiting(listener: Listener) {
  listeners.add(listener);
  return () => { listeners.delete(listener); };
}

export function waitingSnapshot() {
  return { userRequests: userWaits.size, localWaits, bridging };
}

function settle() {
  endBridge();
  settled = true;
}

function endBridge() {
  window.clearTimeout(settleTimer);
  bridging = false;
}

/** تترك القراءات التي بدأت مع ضغطة سابقة لهذا الوقت تكمل بصمت. */
function releaseReads(until: number) {
  for (const wait of userWaits) if (!wait.write && wait.tapAt <= until) userWaits.delete(wait);
  if (userWaits.size === 0) endBridge();
}

/** الشاشة ظهرت جاهزة للعمل: ما بقي من قراءات يكمل بصمت. */
export function screenReady() {
  settle();
  releaseReads(tapAt);
  emit();
}

/**
 * يشغّل قراءة لا ينتظرها المستخدم (استطلاع دوري، شارة، مؤشر). يشمل الطلبات التي تبدأ فوراً داخل الدالة،
 * لا ما يأتي بعد await.
 */
export function inBackground<T>(run: () => T): T {
  backgroundDepth += 1;
  try {
    return run();
  } finally {
    backgroundDepth -= 1;
  }
}

/** داخل inBackground الآن: الطلب الذي يبدأ هنا لم يطلبه المستخدم ولو جاء بعد ضغطة. */
export function isRunningInBackground() {
  return backgroundDepth > 0;
}

/** طلبات الحفظ الجارية (كل ما ليس قراءة)، عدا الدورية في الخلفية. */
export function pendingWrites() {
  return writes;
}

/** طلب بدأ بعد ضغطة أو كتابة من المستخدم بقليل (لا طلب تحميل أو استطلاع في الخلفية). */
export function isUserInitiatedNow() {
  return Date.now() - lastInteraction <= INTERACTION_WINDOW_MS;
}

/** للاختبارات: كأن المستخدم ضغط الآن. */
export function markInteractionForTests() {
  lastInteraction = Date.now();
}

// مؤشر داخل الشاشة ظاهر: المؤشر العام يختفي حتى لا يتكرر.
export function registerLocalWait() {
  if (localWaits === 0) localWaitsSince = Date.now();
  localWaits += 1;
  emit();
  return () => {
    localWaits = Math.max(0, localWaits - 1);
    // انتهى مؤشر الشاشة، فهي جاهزة. ضغطة أحدث من المؤشر لها انتظارها.
    if (localWaits === 0) {
      releaseReads(localWaitsSince);
      if (tapAt <= localWaitsSince) settle();
    }
    emit();
  };
}

export function requestUrl(input: RequestInfo | URL) {
  return typeof input === "string" ? input : input instanceof URL ? input.href : input.url;
}

export function isApiRequest(input: RequestInfo | URL) {
  const url = requestUrl(input);
  return url.startsWith("/api/") || url.includes(`${window.location.origin}/api/`);
}

/** ترويسة تعلّم طلباً دورياً في الخلفية، فلا يُعدّ انتظاراً يراه المستخدم مهما كان توقيته. */
export const BACKGROUND_HEADER = "X-XtraPOS-Background";

/** طلبات دورية معروفة (استطلاع رمز العضوية كل ثانية) لا تُعدّ أبداً، حتى لو بدأت بعد ضغطة مباشرة. */
const BACKGROUND_PATHS = ["/api/pos/membership-counter", "/api/diagnostics/events", "/health"];

export function isBackgroundRequest(input: RequestInfo | URL, init?: RequestInit) {
  const url = requestUrl(input);
  if (BACKGROUND_PATHS.some((path) => url.startsWith(path) || url.includes(`${window.location.origin}${path}`))) return true;
  const headers = new Headers(init?.headers ?? (input instanceof Request ? input.headers : undefined));
  return headers.get(BACKGROUND_HEADER) === "1";
}

const TYPING_FIELD = "textarea, input:not([type=button]):not([type=submit]):not([type=checkbox]):not([type=radio]):not([type=file])";
const SCREEN_KEYBOARD = ".sales-keyboard, .keyboard-dock, .pos-pad, .pos-search-keys";

/** الكتابة ليست انتظاراً: حرف من لوحة المفاتيح (الحقيقية أو على الشاشة) أو وضع المؤشر في حقل. */
function startsWait(event: Event) {
  if (event instanceof KeyboardEvent) return event.key === "Enter" || event.key === " " || /^F\d+$/.test(event.key);
  const target = event.target instanceof Element ? event.target : null;
  if (!target) return true;
  if (target.closest(TYPING_FIELD)) return false;
  const key = target.closest(SCREEN_KEYBOARD) ? target.closest("button") : null;
  return !key || [...(key.textContent ?? "").trim()].length > 1;
}

/** بدأ فور الضغطة، أو تبع طلباً منها. ما يأتي متأخراً وحده (تحديث دوري، عودة الاتصال) ليس انتظار المستخدم. */
function startedByTap() {
  const since = Date.now() - tapAt;
  return since <= TAP_START_MS || ((userWaits.size > 0 || bridging) && since <= INTERACTION_WINDOW_MS);
}

// يلفّ fetch مرة واحدة ويعيد دالة الإزالة.
export function installWaitingActivity() {
  const markInteraction = (event: Event) => {
    lastInteraction = Date.now();
    if (!startsWait(event)) return;
    tapAt = lastInteraction;
    settled = false;
  };
  window.addEventListener("pointerdown", markInteraction, true);
  window.addEventListener("keydown", markInteraction, true);
  const original = window.fetch;
  const wrapped: typeof window.fetch = (input, init) => {
    const tracked = isApiRequest(input) && !isBackgroundRequest(input, init);
    const method = init?.method ?? (input instanceof Request ? input.method : "GET");
    const write = tracked && !["GET", "HEAD"].includes(method.toUpperCase());
    const counted = tracked && backgroundDepth === 0 && startedByTap() && (write || !settled);
    if (!counted && !write) return original(input, init);
    const wait: UserWait = { tapAt, write };
    if (counted) {
      endBridge();
      userWaits.add(wait);
    }
    if (write) writes += 1;
    emit();
    const done = () => {
      if (userWaits.delete(wait) && userWaits.size === 0) {
        const tap = tapAt;
        bridging = true;
        window.clearTimeout(settleTimer);
        // المهلة تنتهي دائماً، حتى لو ضغط المستخدم خلالها؛ والضغطة الأحدث يبقى لها انتظارها.
        settleTimer = window.setTimeout(() => {
          endBridge();
          if (tapAt === tap) settled = true;
          emit();
        }, SETTLE_MS);
      }
      if (write) writes = Math.max(0, writes - 1);
      emit();
    };
    return original(input, init).then(
      (response) => { done(); return response; },
      (error: unknown) => { done(); throw error; },
    );
  };
  window.fetch = wrapped;
  return () => {
    window.removeEventListener("pointerdown", markInteraction, true);
    window.removeEventListener("keydown", markInteraction, true);
    if (window.fetch === wrapped) window.fetch = original;
    settle();
    userWaits.clear();
  };
}
