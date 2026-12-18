/**
 * The app's SQLite database, at the `Database:Path` setting (relative paths are under src/PublicApi).
 *
 * Startup runs `schema.sql`, which creates the tables that do not exist yet. Changing a table that already exists
 * needs a new database: delete the file and start the app again.
 */
import { mkdirSync, readFileSync } from "node:fs";
import path from "node:path";
import { DatabaseSync } from "node:sqlite";
import type { Configuration } from "../configuration.js";
import { PROJECT_DIR } from "../paths.js";

export type Database = DatabaseSync;

const DEFAULT_PATH = "data/eshop.db";
const BUSY_TIMEOUT_MS = 30_000;

export function openDatabase(configuration: Configuration): Database {
  const file = path.resolve(PROJECT_DIR, configuration.get("Database:Path") || DEFAULT_PATH);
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
