# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscriptions (Maxio Advanced Billing)

This is independent of the basket and orders. All three routes require a PublicApi **Bearer** token, not a storefront or Identity cookie. Maxio owns the catalog, customer and recurring billing state. No webhook, database migration or background process is required.

### Configuration

The PublicApi user-secrets store is loaded in Development. Set `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle` there or supply the corresponding `Maxio__...` environment variables. `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, and `MAXIO_DEFAULT_PRODUCT_FAMILY` are fallbacks when the section keys are absent. The site and key determine the environment; `MAXIO_ENVIRONMENT` is not a routing switch. Use a test site and its own key for development.

`Maxio:BaseUrl` is optional. When supplied it replaces the derived site URL, including any path prefix. Only point this at a trusted API because it receives the Basic credentials. Use HTTPS (HTTP is permitted for loopback tests only). Without billing configuration the rest of the shop still works.

### Smoke test from the repository root (PowerShell)

1. Set `$env:UseOnlyInMemoryDatabase='true'` and `$env:DOTNET_ROLL_FORWARD='Major'`, then run `dotnet run --project src/PublicApi --launch-profile PublicApi`.
2. In a second terminal run the following against the HTTPS port printed at startup. The POST creates a real **test-site** subscription and invoice. Use only a sandbox.

```powershell
$api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
$login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$auth = @{ Authorization = "Bearer $($login.token)" }
$plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $auth).plans
$plans | Format-Table
$body = @{ productHandle = ($plans | Where-Object productHandle -eq 'eshop-pro').productHandle } | ConvertTo-Json
Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $auth -ContentType application/json -Body $body | ConvertTo-Json -Depth 5
Invoke-RestMethod "$api/my-subscriptions" -Headers $auth | ConvertTo-Json -Depth 5
```

3. Repeat the POST. Expect `201` on creation and `200` with the **same subscription ID** on replay. Use a different listed `productHandle` for another plan. Prices are integer cents in the stated currency; the billing interval is `interval` × `intervalUnit`. `nextBillingDate` is Maxio's next assessment (or period end if unavailable) and may be null.
4. Run `dotnet test tests/PublicApiIntegrationTests` for offline HTTP contract, concurrency, failure and ownership tests. These replace the Maxio transport; they do not create sandbox records.

### Behavior and operational limits

- The catalog endpoint reads every product page and offers only non-archived, card-optional products in the configured family. Enrollment rechecks the handle and family before writing anything. It uses the default price point and **remittance** (invoice collection, not automatic card payment). An active subscription is not proof that an invoice is paid.
- A customer's unique reference contains the immutable Identity user ID, **not** the email. The server supplies the account email and a generic display name because Identity has no first/last name fields. Only `productHandle` is accepted from the shopper. The subscription has a stable unique reference per user, family and product. A replay returns the current record, including a terminal state; reactivation and plan changes are not part of signup. Account reads query Maxio directly, including existing plans no longer offered.
- If a response is lost, repeat the same request. The API checks references before creating and reconciles uniqueness conflicts against the customer and plan. It never blindly retries POSTs. Invalid inputs return `400`, unavailable plans `404`, provider validation failures `422`, unexpected provider responses `502`, and temporary billing failures `503`.
- Use durable Identity storage and securely provisioned JWT signing credentials in production. In-memory Identity regenerates demo user IDs on each restart. Previous Maxio records remain on the test site and belong to the old IDs.

Contract references: [authentication](https://developers.maxio.com/http/getting-started/authentication), Maxio's official SDK docs for [sites](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/sites.md), [products](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/products.md), [customers](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/customers.md) and [subscriptions](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/subscriptions.md), and [subscription reference uniqueness](https://docs.maxio.com/configuration/importing/import-advanced-billing-subscriptions).

