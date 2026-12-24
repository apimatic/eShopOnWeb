# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

These endpoints use a fresh **PublicApi bearer token**, not the Web cookie. Billing does not create an order or modify a basket. Prices are integer cents in the returned currency. The interval is the number of `intervalUnit`s per billing period.

| Method and route | Result |
| --- | --- |
| `GET /api/subscription-plans` | `plans`: current, non-archived products with handles that do not require a card, scoped to the configured family |
| `POST /api/subscriptions` | Send only `{ "productHandle": "<handle from plans>" }`. Returns `200` with the new or existing `subscription`, including `plan`, `state` and nullable `nextBillingAt`. |
| `GET /api/my-subscriptions` | `subscriptions`: live enrollments in this family for the signed-in shopper. Empty if there is no billing customer. |

### Configuration

In Development, import the provided sandbox environment variables from the repo root (PowerShell). This writes outside the checkout to the PublicApi user-secrets store. Use a secret provider for deployments.

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

The `Maxio` section takes precedence over these environment aliases. `Maxio:BaseUrl` (environment `Maxio__BaseUrl`) optionally replaces the derived site address, including any path prefix. Use HTTPS except for loopback tests. Only configure a trusted destination: it receives the API credential. The subdomain or override determines which site is billed; `MAXIO_ENVIRONMENT` is not a site selector.

### Verify against a sandbox

Run from the repo root in PowerShell. Use the HTTPS port from the PublicApi launch profile.

```powershell
$env:DOTNET_ROLL_FORWARD = 'Major'
$env:UseOnlyInMemoryDatabase = 'true'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

In a second PowerShell window:

```powershell
$api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
$login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$headers = @{ Authorization = "Bearer $($login.token)" }
$plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
$plans | Format-Table
$body = @{ productHandle = $plans[0].handle } | ConvertTo-Json
1..2 | ForEach-Object {
  (Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body).subscription | ConvertTo-Json
}
Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
```

Both POSTs should return the same ID and account readback should show it once. This creates a real sandbox enrollment using **remittance** (invoices, not automatic card collection). Signup uses the account email and a generic shopper label since Identity has no first/last names. The immutable Identity ID is the customer reference. In-memory seeding generates **new IDs on restart**; it does not delete sandbox records. Use a persistent Identity database for durable linkage. Replace the sample JWT signing key and demo credentials before deploying.

The operation is one enrollment per user and product handle, not a resubscribe or plan-change operation. It returns the recorded state even for ended subscriptions. The API checks existing subscriptions, serializes concurrent local signups and sends stable [uniqueness tokens](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention) to protect simultaneous writes across instances. A timeout or conflict triggers a read, not a blind write retry. For `409`, `502` or `503`, check the account before retrying. `400` indicates an invalid request, `404` an unavailable plan and `422` a rejected enrollment. The PublicApi integration tests use an isolated HTTP handler and need no live site.

