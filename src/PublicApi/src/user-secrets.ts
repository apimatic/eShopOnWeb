/**
 * Secrets for local development, kept where `dotnet user-secrets` keeps them: in a JSON file under the user's
 * profile, outside the repository, named by `userSecretsId` in package.json. `pnpm user-secrets` manages them.
 */
import { existsSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import os from "node:os";
import path from "node:path";
import { PROJECT_DIR } from "./paths.js";

export type Secrets = Record<string, unknown>;

export function secretsFile(projectDir = PROJECT_DIR, env: NodeJS.ProcessEnv = process.env): string {
  const root =
    process.platform === "win32"
      ? path.join(env["APPDATA"] || path.join(os.homedir(), "AppData", "Roaming"), "Microsoft", "UserSecrets")
      : path.join(os.homedir(), ".microsoft", "usersecrets");
  return path.join(root, userSecretsId(projectDir), "secrets.json");
}

export function readUserSecrets(projectDir = PROJECT_DIR, env: NodeJS.ProcessEnv = process.env): Secrets {
  const file = secretsFile(projectDir, env);
  return existsSync(file) ? (JSON.parse(readFileSync(file, "utf8")) as Secrets) : {};
}

export function writeUserSecrets(secrets: Secrets, projectDir = PROJECT_DIR): string {
  const file = secretsFile(projectDir);
  mkdirSync(path.dirname(file), { recursive: true });
  writeFileSync(file, JSON.stringify(secrets, null, 2));
  return file;
}

function userSecretsId(projectDir: string): string {
  const manifest = JSON.parse(readFileSync(path.join(projectDir, "package.json"), "utf8")) as { userSecretsId: string };
  return manifest.userSecretsId;
}
