import assert from "node:assert/strict";
import { after, before, test } from "node:test";
import { ADMIN, json, post, send, signIn, startTestServer, type TestServer } from "./support.js";

let server: TestServer;

before(async () => {
  server = await startTestServer();
});

after(() => server.close());

const get = async (route: string) => json(await fetch(server.url + route));

test("lists the seeded brands and types", async () => {
  const { catalogBrands } = await get("/api/catalog-brands");
  const { catalogTypes } = await get("/api/catalog-types");

  assert.deepEqual(
    catalogBrands.map((brand: { name: string }) => brand.name),
    ["Azure", ".NET", "Visual Studio", "SQL Server", "Other"],
  );
  assert.equal(catalogTypes.length, 4);
});

test("pages and filters items", async () => {
  const page = await get("/api/catalog-items?pageSize=5&pageIndex=2");
  const dotnet = await get("/api/catalog-items?catalogBrandId=2");

  assert.equal(page.catalogItems.length, 2);
  assert.equal(page.pageCount, 3);
  assert.deepEqual(new Set(dotnet.catalogItems.map((item: { catalogBrandId: number }) => item.catalogBrandId)), new Set([2]));
});

test("an administrator creates, updates and deletes an item", async () => {
  const admin = await signIn(server.url, ADMIN);
  const newItem = { catalogBrandId: 1, catalogTypeId: 1, name: "Azure Sheet", description: "A sheet", price: 9.5 };

  const created = await post(server.url, "/api/catalog-items", newItem, admin);
  const itemId = (await json(created)).catalogItem.id;
  const updated = await send("PUT", server.url, "/api/catalog-items", { ...newItem, id: itemId, price: 11 }, admin);
  const deleted = await send("DELETE", server.url, `/api/catalog-items/${itemId}`, undefined, admin);

  assert.equal(created.headers.get("location"), `api/catalog-items/${itemId}`);
  assert.equal((await json(updated)).catalogItem.price, 11);
  assert.deepEqual(await json(deleted), { status: "Deleted" });
  assert.equal((await fetch(`${server.url}/api/catalog-items/${itemId}`)).status, 404);
});

test("a duplicate name is a conflict", async () => {
  const existing = { catalogBrandId: 2, catalogTypeId: 2, name: "Roslyn Red T-Shirt", description: "x", price: 1 };

  const response = await post(server.url, "/api/catalog-items", existing, await signIn(server.url, ADMIN));

  assert.equal(response.status, 409);
  assert.deepEqual(await json(response), {
    StatusCode: 409,
    Message: "A catalogItem with name Roslyn Red T-Shirt already exists",
  });
});

test("an invalid body is a bad request with problem details", async () => {
  const response = await post(server.url, "/api/catalog-items", { name: "No price" }, await signIn(server.url, ADMIN));

  assert.equal(response.status, 400);
  assert.equal(response.headers.get("content-type"), "application/problem+json; charset=utf-8");
  assert.deepEqual((await json(response)).errors.Price, ["The Price field is required."]);
});

test("a known route called with another method is not allowed", async () => {
  const response = await send("DELETE", server.url, "/api/catalog-brands", undefined);

  assert.equal(response.status, 405);
  assert.equal(response.headers.get("allow"), "GET");
});
