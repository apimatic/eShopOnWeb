import { mkdtempSync, rmSync } from "node:fs";
import type { AddressInfo } from "node:net";
import os from "node:os";
import path from "node:path";
import { createApp } from "../src/app.js";
import { loadConfiguration } from "../src/configuration.js";
import { DEFAULT_PASSWORD } from "../src/security.js";

export const SHOPPER = "demouser@microsoft.com";
export const ADMIN = "admin@microsoft.com";

export interface TestServer {
  url: string;
  close(): Promise<void>;
}

export function testEnvironment(): NodeJS.ProcessEnv & { root: string } {
  const root = mkdtempSync(path.join(os.tmpdir(), "eshop-test-"));
  return { root, APPDATA: path.join(root, "appdata"), Database__Path: path.join(root, "eshop.db") };
}

export async function startTestServer(): Promise<TestServer> {
  const env = testEnvironment();
  const { app, context } = createApp(loadConfiguration(env));
  const server = app.listen(0, "127.0.0.1");
  await new Promise((resolve) => server.once("listening", resolve));
  const { port } = server.address() as AddressInfo;
  return {
    url: `http://127.0.0.1:${port}`,
    close: () =>
      new Promise((resolve) =>
        server.close(() => {
          context.db.close();
          rmSync(env.root, { recursive: true, force: true });
          resolve();
        }),
      ),
  };
}

export async function signIn(url: string, userName: string): Promise<Record<string, string>> {
  const { token } = await json(await post(url, "/api/authenticate", { Username: userName, Password: DEFAULT_PASSWORD }));
  return { Authorization: `Bearer ${token}` };
}

export const json = async (response: Response): Promise<Record<string, any>> => (await response.json()) as Record<string, any>;

export function post(url: string, route: string, body: unknown, headers: Record<string, string> = {}): Promise<Response> {
  return send("POST", url, route, body, headers);
}

export function send(
  method: string,
  url: string,
  route: string,
  body?: unknown,
  headers: Record<string, string> = {},
): Promise<Response> {
  return fetch(url + route, {
    method,
    headers: { "Content-Type": "application/json", ...headers },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
}
