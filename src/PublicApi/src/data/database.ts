/**
 * The app's SQLite database, at DATABASE_PATH (a relative path is under src/PublicApi).
 *
 * Startup runs `schema.sql`, which creates the tables that do not exist yet. Changing a table that already exists
 * needs a new database: delete the file and start the app again.
 */
import { mkdirSync, readFileSync } from "node:fs";
import path from "node:path";
import { DatabaseSync } from "node:sqlite";
import { PROJECT_DIR } from "../paths.js";
import type { Settings } from "../settings.js";

export type Database = DatabaseSync;

const BUSY_TIMEOUT_MS = 30_000;

export function openDatabase(settings: Settings): Database {
  const file = path.resolve(PROJECT_DIR, settings.DATABASE_PATH);
  mkdirSync(path.dirname(file), { recursive: true });
  const db = new DatabaseSync(file, { timeout: BUSY_TIMEOUT_MS, enableForeignKeyConstraints: true });
  db.exec("PRAGMA journal_mode = WAL");
  db.exec(readFileSync(new URL("./schema.sql", import.meta.url), "utf8"));
  return db;
}

export function inTransaction<T>(db: Database, work: () => T): T {
  db.exec("BEGIN IMMEDIATE");
  try {
    const result = work();
    db.exec("COMMIT");
    return result;
  } catch (error) {
    db.exec("ROLLBACK");
    throw error;
  }
}
