import assert from "node:assert/strict";
import { after, before, test } from "node:test";
import { decodeJwt } from "jose";
import { ADMIN, json, post, SHOPPER, signIn, startTestServer, type TestServer } from "./support.js";

const NEW_ITEM = { catalogBrandId: 1, catalogTypeId: 1, name: "Azure Mug", description: "A mug", price: 9.5 };
let server: TestServer;

before(async () => {
  server = await startTestServer();
});

after(() => server.close());

test("a seeded shopper signs in with the C# field names", async () => {
  const response = await post(server.url, "/api/authenticate", { Username: SHOPPER, Password: "Pass@word1" });
  const body = await json(response);

  assert.equal(response.status, 200);
  assert.equal(body.result, true);
  assert.ok(body.token);
  assert.equal(body.username, SHOPPER);
});

test("a wrong password gets no token", async () => {
  const body = await json(await post(server.url, "/api/authenticate", { username: SHOPPER, password: "wrong" }));

  assert.equal(body.result, false);
  assert.equal(body.token, "");
});

test("staff routes refuse a caller without a token", async () => {
  const response = await post(server.url, "/api/catalog-items", NEW_ITEM);

  assert.equal(response.status, 401);
  assert.equal(response.headers.get("www-authenticate"), "Bearer");
  assert.equal(await response.text(), "");
});

test("staff routes refuse a shopper", async () => {
  const response = await post(server.url, "/api/catalog-items", NEW_ITEM, await signIn(server.url, SHOPPER));

  assert.equal(response.status, 403);
});

test("staff routes accept an administrator", async () => {
  const response = await post(server.url, "/api/catalog-items", NEW_ITEM, await signIn(server.url, ADMIN));

  assert.equal(response.status, 201);
});

test("the token carries the C# claims", async () => {
  const claims = async (userName: string) => decodeJwt((await signIn(server.url, userName)).Authorization!.replace("Bearer ", ""));
  const admin = await claims(ADMIN);
  const shopper = await claims(SHOPPER);

  assert.deepEqual([admin["unique_name"], admin["role"]], [ADMIN, "Administrators"]);
  assert.equal(shopper["unique_name"], SHOPPER);
  assert.equal("role" in shopper, false);
  assert.equal(admin.exp! - admin.nbf!, 7 * 24 * 3600);
});
