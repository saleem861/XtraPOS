/**
 * تخزين الجهاز التابع بلا اتصال (21 ديسمبر 2026): IndexedDB في المتصفح، بأقسام ثابتة.
 * حيث لا يوجد IndexedDB (الاختبارات، متصفح مقيّد) يُستعمل تخزين في الذاكرة لهذه الجلسة.
 */
export type OfflineArea = "meta" | "items" | "users" | "outbox" | "customers" | "inventory";

const AREAS: OfflineArea[] = ["meta", "items", "users", "outbox", "customers", "inventory"];
const DATABASE = "vellpos-offline";
// 2: الزبائن والجرد (المرحلة 3). الترقية تضيف الأقسام الناقصة وتبقي الموجود.
const VERSION = 2;

export interface OfflineStore {
  get<T>(area: OfflineArea, key: string): Promise<T | undefined>;
  put<T>(area: OfflineArea, key: string, value: T): Promise<void>;
  putMany<T>(area: OfflineArea, entries: ReadonlyArray<readonly [string, T]>): Promise<void>;
  delete(area: OfflineArea, key: string): Promise<void>;
  keys(area: OfflineArea): Promise<string[]>;
  all<T>(area: OfflineArea): Promise<T[]>;
  clear(area: OfflineArea): Promise<void>;
}

export function memoryStore(): OfflineStore {
  const data = new Map<OfflineArea, Map<string, unknown>>(AREAS.map((area) => [area, new Map()]));
  const of = (area: OfflineArea) => data.get(area)!;
  // نسخة منفصلة كما في IndexedDB: تعديل القيمة بعد حفظها لا يغيّر المحفوظ.
  const copy = <T,>(value: T): T => (value === undefined ? value : structuredClone(value));
  return {
    get: async <T,>(area: OfflineArea, key: string) => copy(of(area).get(key) as T | undefined),
    put: async (area, key, value) => { of(area).set(key, copy(value)); },
    putMany: async (area, entries) => { for (const [key, value] of entries) of(area).set(key, copy(value)); },
    delete: async (area, key) => { of(area).delete(key); },
    keys: async (area) => [...of(area).keys()],
    all: async <T,>(area: OfflineArea) => [...of(area).values()].map((value) => copy(value as T)),
    clear: async (area) => { of(area).clear(); },
  };
}

function request<T>(value: IDBRequest<T>): Promise<T> {
  return new Promise((resolve, reject) => {
    value.onsuccess = () => resolve(value.result);
    value.onerror = () => reject(value.error);
  });
}

function done(transaction: IDBTransaction): Promise<void> {
  return new Promise((resolve, reject) => {
    transaction.oncomplete = () => resolve();
    transaction.onerror = () => reject(transaction.error);
    transaction.onabort = () => reject(transaction.error);
  });
}

export function indexedDbStore(factory: IDBFactory = indexedDB): OfflineStore {
  let opened: Promise<IDBDatabase> | null = null;
  const open = () => {
    opened ??= new Promise<IDBDatabase>((resolve, reject) => {
      const opening = factory.open(DATABASE, VERSION);
      opening.onupgradeneeded = () => {
        for (const area of AREAS) {
          if (!opening.result.objectStoreNames.contains(area)) opening.result.createObjectStore(area);
        }
      };
      opening.onsuccess = () => resolve(opening.result);
      opening.onerror = () => {
        opened = null;
        reject(opening.error);
      };
    });
    return opened;
  };
  const read = async <T,>(area: OfflineArea, action: (store: IDBObjectStore) => IDBRequest<T>) => {
    const database = await open();
    return request(action(database.transaction(area, "readonly").objectStore(area)));
  };
  const write = async (area: OfflineArea, action: (store: IDBObjectStore) => void) => {
    const database = await open();
    const transaction = database.transaction(area, "readwrite");
    action(transaction.objectStore(area));
    await done(transaction);
  };
  return {
    get: <T,>(area: OfflineArea, key: string) => read(area, (store) => store.get(key) as IDBRequest<T | undefined>),
    put: (area, key, value) => write(area, (store) => { store.put(value, key); }),
    putMany: (area, entries) => write(area, (store) => { for (const [key, value] of entries) store.put(value, key); }),
    delete: (area, key) => write(area, (store) => { store.delete(key); }),
    keys: async (area) => (await read(area, (store) => store.getAllKeys())).map(String),
    all: <T,>(area: OfflineArea) => read(area, (store) => store.getAll() as IDBRequest<T[]>),
    clear: (area) => write(area, (store) => { store.clear(); }),
  };
}

let shared: OfflineStore | null = null;

/** المخزن المشترك: IndexedDB إن وُجد، وإلا الذاكرة. */
export function offlineStore(): OfflineStore {
  shared ??= typeof indexedDB === "undefined" ? memoryStore() : indexedDbStore();
  return shared;
}

/** للاختبارات: مخزن جديد في الذاكرة. */
export function setOfflineStoreForTests(store: OfflineStore = memoryStore()): OfflineStore {
  shared = store;
  return store;
}
