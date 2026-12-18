/**
 * Settings, read the way ASP.NET Core reads them, so that a key such as `Maxio:ApiKey` means the same here.
 *
 * Sources, a later one winning: `appsettings.json`, the user-secrets store (see `user-secrets.ts`), then
 * environment variables. Keys ignore case, and an environment variable spells `:` as `__` (`Maxio__ApiKey`).
 */
import { existsSync, readFileSync } from "node:fs";
import path from "node:path";
import { PROJECT_DIR } from "./paths.js";
import { readUserSecrets } from "./user-secrets.js";

const SEPARATOR = ":";
const ENVIRONMENT_SEPARATOR = "__";

type Settings = Record<string, string>;

export class Configuration {
  readonly #entries = new Map<string, { key: string; value: string }>();

  constructor(...sources: Settings[]) {
    for (const source of sources) {
      for (const [key, value] of Object.entries(source)) {
        this.#entries.set(key.toLowerCase(), { key, value });
      }
    }
  }

  get(key: string): string | undefined {
    return this.#entries.get(key.toLowerCase())?.value;
  }

  require(key: string): string {
    const value = this.get(key);
    if (!value) throw new Error(`The setting ${key} is missing or empty.`);
    return value;
  }

  section(name: string): Settings {
    const prefix = name.toLowerCase() + SEPARATOR;
    const section: Settings = {};
    for (const [lowered, { key, value }] of this.#entries) {
      if (lowered.startsWith(prefix)) section[key.slice(prefix.length)] = value;
    }
    return section;
  }
}

export function loadConfiguration(env: NodeJS.ProcessEnv = process.env, projectDir = PROJECT_DIR): Configuration {
  return new Configuration(
    flatten(readJson(path.join(projectDir, "appsettings.json"))),
    flatten(readUserSecrets(projectDir, env)),
    fromEnvironment(env),
  );
}

export function flatten(node: unknown, prefix = ""): Settings {
  if (node === null || typeof node !== "object") {
    return { [prefix]: node === null || node === undefined ? "" : String(node) };
  }
  const flat: Settings = {};
  for (const [key, child] of Object.entries(node)) {
    Object.assign(flat, flatten(child, prefix ? `${prefix}${SEPARATOR}${key}` : key));
  }
  return flat;
}

function fromEnvironment(env: NodeJS.ProcessEnv): Settings {
  const settings: Settings = {};
  for (const [key, value] of Object.entries(env)) {
    if (value !== undefined) settings[key.replaceAll(ENVIRONMENT_SEPARATOR, SEPARATOR)] = value;
  }
  return settings;
}

function readJson(file: string): unknown {
  return existsSync(file) ? JSON.parse(readFileSync(file, "utf8")) : {};
}
