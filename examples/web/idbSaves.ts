// Target: current browsers with IndexedDB 3.0 (transaction durability option), TypeScript with erasable syntax only.
// Status: untested in a browser. Use: import into the game's web build; call writeSlot from checkpoints and readSlot at start.
// One IndexedDB transaction is atomic, so the new record and the shifted backup commit together or not at all.

export interface SaveRecord {
  schema: number;
  revision: number;
  savedAt: number;
  sha256: string;
  body: Uint8Array;
}

const DB_NAME = "game-saves";
const STORE = "slots";

export function openSaves(): Promise<IDBDatabase> {
  return new Promise((resolve, reject) => {
    const request = indexedDB.open(DB_NAME, 1);
    request.onupgradeneeded = () => request.result.createObjectStore(STORE);
    request.onsuccess = () => resolve(request.result);
    request.onerror = () => reject(request.error);
    request.onblocked = () => reject(new Error("Another tab holds an older version of the database open."));
  });
}

async function sha256Hex(bytes: Uint8Array): Promise<string> {
  const digest = new Uint8Array(await crypto.subtle.digest("SHA-256", bytes as BufferSource));
  return Array.from(digest, (b) => b.toString(16).padStart(2, "0")).join("");
}

/** Asks the browser not to evict this origin's storage under pressure. The answer can be no; ask once, after a user gesture. */
export async function requestPersistence(): Promise<boolean> {
  return (await navigator.storage?.persist?.()) ?? false;
}

export class QuotaError extends Error {}

export async function writeSlot(db: IDBDatabase, slot: string, schema: number, body: Uint8Array): Promise<SaveRecord> {
  const current = await readRecord(db, `${slot}/cur`);
  const record: SaveRecord = {
    schema,
    revision: (current?.revision ?? 0) + 1,
    savedAt: Date.now(),
    sha256: await sha256Hex(body),
    body,
  };
  await new Promise<void>((resolve, reject) => {
    // "strict" asks the browser to confirm the data reached persistent storage before the transaction completes.
    const tx = db.transaction(STORE, "readwrite", { durability: "strict" });
    const store = tx.objectStore(STORE);
    if (current) store.put(current, `${slot}/prev`);
    store.put(record, `${slot}/cur`);
    tx.oncomplete = () => resolve();
    tx.onabort = () => {
      const error = tx.error;
      reject(error?.name === "QuotaExceededError" ? new QuotaError("Storage is full.") : (error ?? new Error("Transaction aborted.")));
    };
  });
  return record;
}

function readRecord(db: IDBDatabase, key: string): Promise<SaveRecord | undefined> {
  return new Promise((resolve, reject) => {
    const request = db.transaction(STORE, "readonly").objectStore(STORE).get(key);
    request.onsuccess = () => resolve(request.result as SaveRecord | undefined);
    request.onerror = () => reject(request.error);
  });
}

async function isValid(record: SaveRecord | undefined): Promise<boolean> {
  return !!record && record.body instanceof Uint8Array && record.body.length < 32 * 1024 * 1024 &&
    Number.isSafeInteger(record.schema) && (await sha256Hex(record.body)) === record.sha256;
}

/** Newest valid record, falling back to the previous one. Null means there is nothing usable. */
export async function readSlot(db: IDBDatabase, slot: string): Promise<{ record: SaveRecord; recovered: boolean } | null> {
  const cur = await readRecord(db, `${slot}/cur`);
  if (cur && (await isValid(cur))) return { record: cur, recovered: false };
  const prev = await readRecord(db, `${slot}/prev`);
  if (prev && (await isValid(prev))) return { record: prev, recovered: true };
  return null;
}

/** The last event a page can rely on seeing is the change to hidden; start the write there, not on unload. */
export function saveWhenHidden(capture: () => Promise<void>): void {
  document.addEventListener("visibilitychange", () => {
    if (document.visibilityState === "hidden") void capture();
  });
}
