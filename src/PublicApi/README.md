# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Recurring subscriptions

PublicApi uses Maxio Advanced Billing for the plan catalog, customers and subscriptions. This flow is independent of the basket and checkout. Use a fresh JWT from `POST /api/authenticate` on all three routes. The token identifies the Identity user and PublicApi reads their current email from Identity.

| Request | Successful result |
| --- | --- |
| `GET /api/subscription-plans` | `plans` lists the configured family's unarchived products that have handles and allow card-free signup. |
| `POST /api/subscriptions` | Send only `{"productHandle":"<handle from plans>"}`. The response contains `subscription`. Expect 201 for a new enrollment or 200 for an existing one. |
| `GET /api/my-subscriptions` | `subscriptions` contains the caller's subscriptions for this family, including historical states. A new shopper gets an empty list. |

Each subscription includes its ID, plan, state and nullable `nextBillingDate` with time zone offset. The plan carries the recurring `priceInCents`, currency and interval. Account reads use the price on the subscription, which can differ from today's catalog price. Card-free enrollment uses invoicing, with remittance on Relationship Invoicing sites. Active status does not establish that an invoice has been paid.

### Local sandbox

Run these PowerShell commands from the repository root with the sandbox environment variables available. The first command group imports the settings into the PublicApi user-secrets store outside the checkout. Skip the import if already configured.

```powershell
@{
    'Maxio:ApiKey' = $env:MAXIO_API_KEY
    'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
    'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi

$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

The optional `Maxio:BaseUrl` replaces the subdomain-derived API base, preserving any path prefix. Use HTTPS for credentials. HTTP is permitted only for loopback tests. Keep all settings outside source control.

In a second PowerShell terminal, run the following against that same process. The POST creates a real sandbox enrollment. Replace the plan name if testing a different catalog.

```powershell
$api = 'https://localhost:22523/api'
$login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$headers = @{ Authorization = "Bearer $($login.token)" }
$plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
$plans | Format-Table
$plan = $plans | Where-Object name -eq 'Pro Plan'
$body = @{ productHandle = $plan.productHandle } | ConvertTo-Json
1..2 | ForEach-Object {
    (Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body).subscription
}
Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
```

Both POSTs should return the same subscription ID, with one matching account entry. The in-memory provider generates new Identity IDs on restart, so restarting can create a new sandbox customer for the demo login. Persistent Identity storage preserves customer references across restarts.

### Operational behavior

* Customers are keyed by the Identity ID via a Maxio reference. The sample account has no given or family name, so new billing profiles use the display name `eShop Shopper`.
* A shopper can enroll in different products. Repeating the same handle returns the existing subscription unless it is canceled, expired or failed to create. PublicApi serializes concurrent signups per shopper and uses [Maxio duplicate prevention](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention) across hosts. It rechecks Maxio after conflicts.
* Missing or malformed input returns 400. Unavailable plans return 404. A 409 means the outcome is unconfirmed. A 422 indicates a rejected request. Upstream failures return 502 or 503 without forwarding billing payloads. After a timeout or 409, check the account before retrying the same handle.
* Run `dotnet test tests/PublicApiIntegrationTests` to exercise the routes with an in-process billing handler and no sandbox writes.

