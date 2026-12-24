# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscriptions (Maxio Advanced Billing)

PublicApi uses the operations and schemas in `maxio-spec/maxio/openapi.yaml`. Billing is independent of basket and order checkout. Card-free enrollment uses Relationship Invoicing (`remittance`): **a recurring invoice is not a card payment**. Use a sandbox site.

### Local verification (PowerShell, from repository root)

On a fresh machine, load the sandbox settings into PublicApi's Development user-secrets. Skip this step if already configured:

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

By default the API uses the OpenAPI server `https://{site}.chargify.com`. To override it, set `Maxio:BaseUrl` (or `Maxio__BaseUrl` in the process environment) to the trusted API base, including any path prefix. This replaces the entire derived address and receives the Basic credentials. Never point it at an untrusted host. Outside Development use a secret provider for the same `Maxio:` keys.

1. Start PublicApi with `UseOnlyInMemoryDatabase` enabled:

```powershell
$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

2. In a second PowerShell window use the printed HTTPS address. Obtain a fresh bearer token (not a Web cookie) and list available plans:

```powershell
$api = 'https://localhost:56103/api'
$login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$headers = @{ Authorization = "Bearer $($login.token)" }
(Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
```

3. Select a listed handle. Run the POST twice, then check the account:

```powershell
$body = @{ productHandle = (Read-Host 'Plan handle') } | ConvertTo-Json
1..2 | ForEach-Object {
  Invoke-RestMethod "$api/subscriptions" -Method Post -ContentType application/json -Headers $headers -Body $body | ConvertTo-Json -Depth 5
}
Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
```

A new enrollment returns `201`; a repeat returns `200` with the same subscription ID. Each subscription includes its plan, recurring price in cents, interval, currency, state and nullable next billing date. Account reads come from Maxio, using `product_price_in_cents` for versioned pricing and `next_assessment_at` (or `current_period_ends_at`) for the next billing date. The catalog excludes archived plans and plans requiring card capture.

### Identity and retries

- The JWT's immutable Identity ID determines the customer reference. The email comes from Identity. Since the store has no personal name fields, new customers use the display name “eShop Shopper”. Never send a customer ID, price or email in the request.
- Enrollment is one subscription per shopper and plan handle, including returning an existing subscription in a non-active state. The service serializes enrollment per shopper using the shared Identity SQL Server database's application locks, or a process-local lock in memory. It checks Maxio before writing and never blindly retries a POST. After a timeout, check the account and retry the same handle. A different handle is a separate enrollment, not a plan change.
- In-memory Identity creates **new user IDs on restart**. Existing Maxio subscriptions survive, but a reseeded login is a different shopper. Use persistent Identity for stable account ownership. No billing tables or migrations are needed.
- `400` means invalid input, `401` requires a fresh login, `404` means unavailable plan, `422` means enrollment was rejected, and `502`/`503` indicate upstream or configuration errors. Raw billing messages are not returned.

Run `dotnet test tests/PublicApiIntegrationTests` for isolated HTTP tests without Maxio writes.

