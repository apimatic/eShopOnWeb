# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscription billing

These JWT-only endpoints are independent of basket and order checkout:

| Endpoint | Result |
| --- | --- |
| `GET /api/subscription-plans` | Non-archived, card-optional plans with a handle from the configured Maxio product family. Prices are in cents in the site's primary currency. |
| `POST /api/subscriptions` | Send `{ "planHandle": "<handle>" }`. Returns `201` on enrollment or `200` with the existing subscription on replay. An unavailable plan returns `404`. |
| `GET /api/my-subscriptions` | Lists the signed-in user's subscriptions from Maxio, or `[]` if they have no Maxio customer. |

Subscription responses include the plan, subscribed recurring price (not the invoice total), currency, raw Maxio state, and next scheduled assessment (`nextBillingDate`, nullable). The app does not collect payment details or automatically charge a card. Maxio invoices the shopper for manual payment (`remittance` on Relationship Invoicing sites, `invoice` on legacy Statements sites). Configure the family with plans that can enroll without a stored payment method or additional billing details. Archived plans remain visible on existing subscriptions.

### Run against the sandbox

From the repository root, with the assigned sandbox environment variables already present, run in PowerShell:

```powershell
if (!$env:MAXIO_API_KEY -or !$env:MAXIO_SITE_SUBDOMAIN -or !$env:MAXIO_DEFAULT_PRODUCT_FAMILY) {
    throw 'Load the assigned Maxio sandbox variables first.'
}
@{
    'Maxio:ApiKey' = $env:MAXIO_API_KEY
    'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
    'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi

dotnet dev-certs https --check --trust
$env:UseOnlyInMemoryDatabase = 'true'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

The `PublicApi` launch profile sets `Development` and uses its assigned ports. Use the HTTPS origin printed at startup (not the Web host). `Maxio:BaseUrl` optionally replaces the derived `https://{Subdomain}.chargify.com/` base, including any path prefix; set it only if needed (for example for an EU-hosted site). `Development` verifies Maxio's test-site flag before enrollment. If the ASP.NET Core 8 runtime isn't installed locally, set `DOTNET_ROLL_FORWARD=Major` before running.

In a second PowerShell terminal:

```powershell
$api = 'https://localhost:<PublicApi HTTPS port>'
$login = @{ username = 'demouser@microsoft.com'; password = Read-Host 'Demo password' }
$auth = Invoke-RestMethod "$api/api/authenticate" -Method Post -ContentType 'application/json' -Body ($login | ConvertTo-Json)
if (!$auth.token) { throw 'Authentication failed.' }
$headers = @{ Authorization = "Bearer $($auth.token)" }
$plans = @(Invoke-RestMethod "$api/api/subscription-plans" -Headers $headers)
$plans | Format-Table handle, priceInCents, currency, interval, intervalUnit
$body = @{ planHandle = Read-Host 'Plan handle from list' } | ConvertTo-Json
$first = Invoke-RestMethod "$api/api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body $body
$again = Invoke-RestMethod "$api/api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body $body
$first
if ($first.id -ne $again.id) { throw 'Replay returned a different subscription.' }
Invoke-RestMethod "$api/api/my-subscriptions" -Headers $headers
```

Use the repo's [seeded demo password](../ApplicationCore/Constants/AuthorizationConstants.cs). The account list should contain the same ID. Repeat with another plan to see both subscriptions for the same account. Without a bearer token, all three billing routes return `401`. Stop the host with Ctrl+C. Keep the same in-memory run for the whole check: restarting creates new local demo identities, so the new JWT user ID no longer links to the previous Maxio customer.

### Operational notes

- The identity link is the immutable eShop Identity user ID in the JWT, not an email or caller-supplied customer ID. Maxio owns the customer and subscription records; no new database or migration is needed. Outside local demos, use a persistent identity store.
- One enrollment per user and plan handle is supported. A replay returns the existing subscription even if it has ended; reactivation and plan changes are outside this API. Do not repurpose catalog handles or edit/delete the eShop references in Maxio. A stable Maxio subscription reference persists beyond the duplicate-prevention window; the stable request token also protects against overlapping in-flight requests. A timeout or `503` can occur before the result is visible: retry the same user/plan request, not a new enrollment. A Maxio validation rejection can consume the request token until its configured expiry; see the Duplicate Prevention settings when correcting billing configuration.
- For deployment, set `Authentication:JwtSigningKey` to 32 cryptographically random bytes encoded in Base64, outside the repository. PublicApi requires a custom signing key when Maxio is configured outside `Development`; set the same key on Web if it issues tokens for PublicApi. With a custom key outside Development, both hosts stop creating demo users. Remove or disable demo accounts already present in a persistent deployment database before enabling billing. Reauthenticate to get tokens with the user ID claim.
- Provider contract: [Advanced Billing OpenAPI](https://developers.maxio.com/static/exports/maxio-advanced-billing-openapi31json.json), [duplicate prevention](https://developers.maxio.com/http/getting-started/about-the-api/duplicate-prevention), [subscription reference uniqueness](https://docs.maxio.com/configuration/importing/import-advanced-billing-subscriptions#re-run-an-import-file).

