import assert from "node:assert/strict";
import { test } from "node:test";
import { loadSettings } from "../src/settings.js";

test("settings come from environment variables of the same name", () => {
  const settings = loadSettings({ DATABASE_PATH: "elsewhere.db", PORT: "6001" });

  assert.equal(settings.DATABASE_PATH, "elsewhere.db");
  assert.equal(settings.PORT, 6001);
});

test("settings have defaults", () => {
  assert.deepEqual(loadSettings({}), {
    HOST: "127.0.0.1",
    PORT: 5099,
    DATABASE_PATH: "data/eshop.db",
    CATALOG_BASE_URL: "",
    MAXIO_API_KEY: "",
    MAXIO_SITE_SUBDOMAIN: "",
    MAXIO_ENVIRONMENT: "",
  });
});

test("the Maxio environment is read case-insensitively, and an unknown one is refused", () => {
  assert.equal(loadSettings({ MAXIO_ENVIRONMENT: "eu" }).MAXIO_ENVIRONMENT, "EU");
  assert.throws(() => loadSettings({ MAXIO_ENVIRONMENT: "moon" }));
});
