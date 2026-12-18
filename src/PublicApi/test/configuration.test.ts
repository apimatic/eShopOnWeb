import assert from "node:assert/strict";
import { mkdirSync, writeFileSync } from "node:fs";
import path from "node:path";
import { test } from "node:test";
import { loadConfiguration } from "../src/configuration.js";
import { secretsFile } from "../src/user-secrets.js";
import { testEnvironment } from "./support.js";

test("an environment variable overrides appsettings using double underscores", () => {
  const configuration = loadConfiguration({
    ...testEnvironment(),
    Database__Path: "elsewhere.db",
    Maxio__BaseUrl: "http://mock",
  });

  assert.equal(configuration.get("Database:Path"), "elsewhere.db");
  assert.equal(configuration.get("maxio:baseurl"), "http://mock");
  assert.deepEqual(configuration.section("Maxio"), { BaseUrl: "http://mock" });
});

test("user secrets sit between appsettings and the environment", () => {
  const env = testEnvironment();
  const file = secretsFile(undefined, env);
  mkdirSync(path.dirname(file), { recursive: true });
  writeFileSync(file, JSON.stringify({ "Maxio:ApiKey": "from-secrets", "Maxio:Subdomain": "from-secrets" }));

  const configuration = loadConfiguration({ ...env, MAXIO__SUBDOMAIN: "from-environment" });

  assert.equal(configuration.get("Maxio:ApiKey"), "from-secrets");
  assert.equal(configuration.get("Maxio:Subdomain"), "from-environment");
});

test("the secrets file is outside the repository", () => {
  const repository = path.resolve(import.meta.dirname, "..", "..", "..");

  const relative = path.relative(repository, secretsFile());

  assert.ok(relative.startsWith("..") || path.isAbsolute(relative));
});
