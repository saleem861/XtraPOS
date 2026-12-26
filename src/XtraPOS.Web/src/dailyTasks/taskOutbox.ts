import { DailyTaskError, type DailyTasksClient, type FieldValues, type MyTasks } from "../api/dailyTasks";

/** صورة أو فيديو التُقط ولم يصل بعد. يبقى على الجهاز حتى يؤكد الخادم وصوله. */
export interface PendingFile { key: string; owner: string; item: string; field: string; video: boolean; data: string; type: string; thumb: string | null; takenAt: string }

/** ما ضغطه الموظف ولم يصل. key ثابت: إعادة الإرسال لا تُسجَّل مرتين. time بساعة الجهاز، ويُرسل منها ما مضى فقط. */
export interface QueuedAct { item: string; owner: string; title: string; action: "draft" | "done" | "unable"; values: FieldValues; reason?: string; version: number; key: string; time: number; error?: string }

interface Store<T> { put(key: string, value: T): Promise<void>; delete(key: string): Promise<void>; all(): Promise<T[]> }
export interface TaskStores { files: Store<PendingFile>; acts: Store<QueuedAct> }

export function memoryStores(): TaskStores {
  const area = <T,>(): Store<T> => {
    const data = new Map<string, T>();
    return { put: async (key, value) => { data.set(key, structuredClone(value)); }, delete: async (key) => { data.delete(key); }, all: async () => [...data.values()].map((value) => structuredClone(value)) };
  };
  return { files: area(), acts: area() };
}

/** قاعدة مستقلة عن «vellpos-offline»: تلك مشتركة مع عامل الخدمة بإصدار ثابت. */
function browserStores(): TaskStores {
  let opened: Promise<IDBDatabase> | null = null;
  const open = () => {
    opened ??= new Promise<IDBDatabase>((resolve, reject) => {
      const request = indexedDB.open("vellpos-tasks", 1);
      request.onupgradeneeded = () => { for (const name of ["files", "acts"]) request.result.createObjectStore(name); };
      request.onsuccess = () => resolve(request.result);
      request.onerror = () => { opened = null; reject(request.error); };
    });
    return opened;
  };
  const area = <T,>(name: string): Store<T> => {
    async function run<R>(mode: IDBTransactionMode, action: (store: IDBObjectStore) => IDBRequest<R>): Promise<R> {
      const transaction = (await open()).transaction(name, mode);
      const request = action(transaction.objectStore(name));
      return new Promise((resolve, reject) => {
        transaction.oncomplete = () => resolve(request.result);
        transaction.onerror = () => reject(transaction.error);
        transaction.onabort = () => reject(transaction.error);
      });
    }
    return {
      put: async (key, value) => { await run("readwrite", (store) => store.put(value, key)); },
      delete: async (key) => { await run("readwrite", (store) => store.delete(key)); },
      all: () => run("readonly", (store) => store.getAll()) as Promise<T[]>,
    };
  };
  return { files: area("files"), acts: area("acts") };
}

let shared: TaskStores | null = null;
const defaultStores = () => (shared ??= typeof indexedDB === "undefined" ? memoryStores() : browserStores());

export interface OutboxState { files: PendingFile[]; acts: QueuedAct[] }

/** انقطاع أو جلسة منتهية أو خادم متعطل: يُعاد لاحقاً. غيرها رفض له سبب. */
const retryLater = (failure: unknown) => !(failure instanceof DailyTaskError) || failure.status === 0 || failure.status === 401 || failure.status >= 500;

/** صندوق إرسال المهام لموظف واحد على هذا الجهاز. */
export function createTaskOutbox(client: Pick<DailyTasksClient, "act" | "upload">, owner: string, stores: TaskStores = defaultStores()) {
  let state: OutboxState = { files: [], acts: [] };
  const listeners = new Set<() => void>();
  const emit = (next: OutboxState) => { state = next; for (const listener of listeners) listener(); };
  const loaded = Promise.all([stores.files.all(), stores.acts.all()]).then(
    ([files, acts]) => emit({ files: [...files.filter((file) => file.owner === owner && !state.files.some((own) => own.key === file.key)), ...state.files], acts: [...acts.filter((act) => act.owner === owner && !state.acts.some((own) => own.item === act.item)), ...state.acts] }),
    () => undefined,
  );
  let sending: Promise<MyTasks | null> | null = null;

  async function keep(act: QueuedAct) {
    emit({ ...state, acts: [...state.acts.filter((entry) => entry.item !== act.item), act] });
    await stores.acts.put(`${owner}:${act.item}`, act);
  }
  async function forget(item: string) {
    emit({ ...state, acts: state.acts.filter((entry) => entry.item !== item) });
    await stores.acts.delete(`${owner}:${item}`);
  }
  async function dropFile(key: string) {
    emit({ ...state, files: state.files.filter((file) => file.key !== key) });
    await stores.files.delete(key);
  }

  const uploads = new Map<string, Promise<void>>();
  /** يرمي DailyTaskError. الرفض النهائي يحذف الملف من الجهاز. */
  function upload(file: PendingFile): Promise<void> {
    const running = uploads.get(file.key);
    if (running) return running;
    const job = (async () => {
      try {
        await client.upload(file.item, { key: file.key, field: file.field, data: file.data, thumb: file.thumb, takenAt: file.takenAt });
      } catch (failure) {
        if (!retryLater(failure)) await dropFile(file.key);
        throw failure;
      }
      await dropFile(file.key);
    })().finally(() => uploads.delete(file.key));
    uploads.set(file.key, job);
    return job;
  }

  async function sendAll(): Promise<MyTasks | null> {
    await loaded;
    let latest: MyTasks | null = null;
    for (const act of state.acts.filter((entry) => !entry.error)) {
      try {
        // الصور أولاً: التسليم لا يُقبل قبل وصولها.
        for (const file of state.files.filter((entry) => entry.item === act.item)) await upload(file);
        latest = await client.act(act.item, { action: act.action, key: act.key, version: act.version, values: act.values, reason: act.reason, agoSeconds: Math.max(0, Math.round((Date.now() - act.time) / 1000)) });
        if (state.acts.find((entry) => entry.item === act.item)?.key === act.key) await forget(act.item);
      } catch (failure) {
        if (retryLater(failure)) return latest;
        // رُفض: يبقى ما كتبه الموظف مع السبب حتى يراجعه.
        await keep({ ...act, error: (failure as Error).message });
      }
    }
    for (const file of state.files) {
      try { await upload(file); } catch (failure) { if (retryLater(failure)) return latest; }
    }
    return latest;
  }

  return {
    loaded,
    state: () => state,
    subscribe(listener: () => void) { listeners.add(listener); return () => { listeners.delete(listener); }; },
    /** يُحفظ على الجهاز أولاً ثم يُرفع: إغلاق التطبيق أثناء الرفع لا يضيّع الصورة. */
    async addFile(file: Omit<PendingFile, "owner">): Promise<void> {
      const saved = { ...file, owner };
      emit({ ...state, files: [...state.files, saved] });
      const kept = await stores.files.put(saved.key, saved).then(() => true, () => false);
      try { await upload(saved); } catch (failure) {
        if (retryLater(failure) && kept) return;
        await dropFile(saved.key).catch(() => undefined);
        throw failure;
      }
    },
    dropFile,
    /** رفع ما بقي من ملفات مهمة قبل تسليمها. */
    async uploadFor(item: string) { await loaded; for (const file of state.files.filter((entry) => entry.item === item)) await upload(file); },
    queue: (act: Omit<QueuedAct, "owner">) => keep({ ...act, owner }),
    forget,
    /** يرسل المحفوظ بالترتيب، مرة واحدة في الوقت نفسه. يعيد آخر حالة من الخادم إن أُرسل شيء. */
    flush(): Promise<MyTasks | null> { return (sending ??= sendAll().finally(() => { sending = null; })); },
  };
}
export type TaskOutbox = ReturnType<typeof createTaskOutbox>;

/** آخر مهام اليوم كما وصلت، لفتح الشاشة بلا اتصال. */
const DAY_MS = 18 * 3600000;
const mineKey = (owner: string) => `xtrapos.tasks.mine.${owner}`;
export function rememberMine(owner: string, mine: MyTasks) {
  try { localStorage.setItem(mineKey(owner), JSON.stringify({ at: Date.now(), mine })); } catch { /* التخزين ممتلئ أو ممنوع */ }
}
export function recallMine(owner: string): MyTasks | null {
  try {
    const saved = JSON.parse(localStorage.getItem(mineKey(owner)) ?? "null") as { at: number; mine: MyTasks } | null;
    const passed = Date.now() - (saved?.at ?? 0);
    return saved?.mine?.enabled && passed < DAY_MS ? { ...saved.mine, now: new Date(Date.parse(saved.mine.now) + passed).toISOString() } : null;
  } catch { return null; }
}

/** ما يكتبه الموظف قبل الحفظ: كاميرا الهاتف قد تعيد تحميل التطبيق وهي مفتوحة. */
const typingKey = (item: string) => `xtrapos.tasks.typing.${item}`;
export function keepTyping(item: string, version: number, values: FieldValues | null) {
  try {
    if (values) localStorage.setItem(typingKey(item), JSON.stringify({ version, values }));
    else localStorage.removeItem(typingKey(item));
  } catch { /* التخزين ممتلئ أو ممنوع */ }
}
export function typedValues(item: string, version: number): FieldValues | null {
  try {
    const saved = JSON.parse(localStorage.getItem(typingKey(item)) ?? "null") as { version: number; values: FieldValues } | null;
    return saved?.version === version ? saved.values : null;
  } catch { return null; }
}
