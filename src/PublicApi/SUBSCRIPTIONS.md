# Subscription API

Subscriptions are independent of baskets and orders. Maxio Advanced Billing is the billing system of record; only an enrollment reservation is stored locally. All three endpoints require a PublicApi JWT:

* `GET /api/subscription-plans` lists the configured product family's unarchived products. Prices are the catalog product price in cents, in the site's default currency, for the stated interval. `requiresPaymentMethod` indicates whether the product requires a payment profile.
* `POST /api/subscriptions` accepts `{ "productHandle": "..." }`. The handle must be in that family and must not require a payment profile. A successful response contains the subscription's product, recurring product price, currency, state, scheduled period end (`nextBillingAt`), and next assessment/retry. Maxio may apply additional charges, taxes or discounts, so the product price is not necessarily the invoice total.
* `GET /api/my-subscriptions` lists only the authenticated user's Maxio subscriptions. The caller cannot select another account.

No card is collected here. Paid subscriptions use invoice collection: `remittance` for Relationship Invoicing sites, otherwise `invoice`, as specified by Maxio's `Collection-Method` schema. This creates a real bill on the configured site; use a sandbox when testing.

## Local sandbox

1. Set the sandbox-provided `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, `MAXIO_DEFAULT_PRODUCT_FAMILY`, and `MAXIO_ENVIRONMENT` environment variables. Confirm the site is a sandbox. Store the first three in the PublicApi user-secret store (outside the repository):

   ```bash
   dotnet user-secrets set 'Maxio:ApiKey' "$MAXIO_API_KEY" --project src/PublicApi
   dotnet user-secrets set 'Maxio:Subdomain' "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
   dotnet user-secrets set 'Maxio:ProductFamilyHandle' "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
   ```

   The application also maps the named environment variables when the corresponding `Maxio:` setting is absent. An optional `Maxio:BaseUrl` overrides the derived `https://{subdomain}.chargify.com` address. It may include an API path prefix; HTTPS is required except for loopback test servers. EU sites can set the appropriate spec-defined base URL explicitly.
2. Start the API on an available assigned port; `global.json` permits the installed newer SDK and the in-memory database needs no SQL Server:

   ```bash
   export ASPNETCORE_ENVIRONMENT=Development UseOnlyInMemoryDatabase=true DOTNET_ROLL_FORWARD=Major
   export API_URL="https://localhost:$APP_PORT_BLOCK_BASE"
   dotnet run --project src/PublicApi --no-launch-profile --urls "$API_URL"
   ```

3. In another shell, authenticate with the seeded **development-only** account, then list plans, choose a returned handle, subscribe, and list your subscriptions:

   ```bash
   API_URL="https://localhost:$APP_PORT_BLOCK_BASE"
   TOKEN=$(curl -sS "$API_URL/api/authenticate" -H 'Content-Type: application/json' \
     -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}' \
     | python -c 'import json,sys; print(json.load(sys.stdin)["token"])')
   curl -sS "$API_URL/api/subscription-plans" -H "Authorization: Bearer $TOKEN"
   PLAN_HANDLE='replace-with-a-returned-handle'
   curl -sS "$API_URL/api/subscriptions" -H "Authorization: Bearer $TOKEN" \
     -H 'Content-Type: application/json' -d "{\"productHandle\":\"$PLAN_HANDLE\"}"
   curl -sS "$API_URL/api/my-subscriptions" -H "Authorization: Bearer $TOKEN"
   ```

   A second POST for the same user and plan returns the same subscription, or `202 pending` while its outcome is being resolved. The in-memory provider loses both users and reservations on restart; it is for demonstration only.

## Deployment and recovery

* Use a shared SQL Server catalog database and apply the included EF migration before serving traffic. The unique reservation key permits at most one subscription-create dispatch per user and product across participating application instances. One reservation represents one lifetime enrollment intent for that user/product; this API does not currently implement cancellation or resubscription.
* Maxio does not document an idempotency key or uniqueness of subscription references. A process failure, rejected request or lost response after dispatch can leave a reservation pending. A retry looks up the existing reference but **never dispatches a second create**. A lookup miss is not proof that a delayed request cannot complete. Pending cases require operator reconciliation against Maxio; do not simply delete a reservation and retry. Other systems creating subscriptions directly in Maxio are outside this API's coordination.
* Set a private, high-entropy `Jwt:Key` (at least 32 UTF-8 bytes, e.g. via `Jwt__Key` or a secret manager) for PublicApi and every host issuing tokens. PublicApi refuses to start without it outside Development. The repository's shared example signing key and seeded accounts are **not suitable for production**. New demo accounts are seeded only in Development; remove or disable any that were previously seeded in an existing production database. Configure HTTPS and review the reference application's existing identity/security settings before deployment.
* Configure Maxio values through secret management. `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, and optional `Maxio:BaseUrl` are the supported configuration keys. No Maxio API key should be committed, logged, or sent to a client.
