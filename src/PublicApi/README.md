# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

These endpoints are separate from the basket and checkout. Use a **sandbox** site with Relationship Invoicing enabled. Enrollment uses Maxio's `remittance` collection method: Maxio issues invoices, not card charges. An active subscription does **not** imply its invoice has been paid.

### Run locally (PowerShell, repository root)

The first block is only needed to provision a new developer machine. It passes JSON by stdin, not through a file in the checkout. The supplied `MAXIO_ENVIRONMENT` is a hosting region, not a sandbox switch. Verify that the selected site is a test site before subscribing.

```powershell
@{
    'Maxio:ApiKey' = $env:MAXIO_API_KEY
    'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
    'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

`Maxio:BaseUrl` is optional. Set it via `Maxio__BaseUrl` or user-secrets to use a different API root, including a path prefix, instead of `https://{Subdomain}.chargify.com/`. Use HTTPS (HTTP allowed only for loopback tests). Never point it at an untrusted server: it receives the API key. Without billing settings only the billing endpoints are unavailable.

```powershell
$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

In another PowerShell window, use the PublicApi profile's HTTPS address. Sign in again after restarting: in-memory Identity creates new user IDs. For persistent accounts the same Identity ID maps to the same Maxio customer across restarts.

```powershell
$api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
$login = @{ username='demouser@microsoft.com'; password='Pass@word1' } | ConvertTo-Json
$jwt = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body $login
$headers = @{ Authorization = "Bearer $($jwt.token)" }
$plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
$plans | Format-Table
$body = @{ productHandle = (Read-Host 'Enter a listed productHandle') } | ConvertTo-Json
Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body | ConvertTo-Json -Depth 5
Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
```

- `GET /api/subscription-plans` returns unarchived, card-optional products with handles from the configured family. `priceInCents` is the recurring product price, not an invoice total.
- `POST /api/subscriptions` takes only `productHandle`. The bearer token identifies the Identity user; the account supplies the email. Identity does not store personal names, so the required customer name is the generic “eShop Shopper”. A new enrollment returns 201. Repeating the call returns 200 and the same subscription, even if its state has changed. This endpoint does not reactivate canceled subscriptions or switch plans.
- `GET /api/my-subscriptions` reads current data from Maxio, including `state`, `currency`, and `nextBillingDate` (Maxio `next_assessment_at`, possibly null). It returns an empty array for an unmapped account without creating a customer.
- Maxio customer references use `eshop-{IdentityId}` and subscription references use `eshop-{MaxioCustomerId}-{productHandle}`. Reserve these namespaces on the site. Duplicate submissions reconcile against Maxio. No local billing mirror or migration is needed.
- Missing/unknown plans return 400, billing validation failures 422, and upstream failures 502/503/504. After a network failure, check the account before resubmitting the same handle. Run `dotnet test tests/PublicApiIntegrationTests` for offline HTTP contract and concurrency tests.

Contract references: [Maxio authentication](https://github.com/maxio-com/ab-dotnet-sdk#readme), [family handle and pagination](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/list-products-for-product-family-input.md), [customer lookup, creation and subscription listing](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/customers.md), [subscription creation](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/create-subscription), [collection methods](https://developers.maxio.com/http/advanced-billing-api/models/enumerations/collection-method), [unique subscription references](https://docs.maxio.com/configuration/importing/import-advanced-billing-subscriptions).

