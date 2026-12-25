# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi reads `Maxio:ApiKey`, `Maxio:Subdomain` and `Maxio:ProductFamilyHandle` from .NET configuration (including development user-secrets). The corresponding fallbacks are `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN` and `MAXIO_DEFAULT_PRODUCT_FAMILY`. Optional `Maxio:BaseUrl` replaces the entire derived server address; any path prefix is preserved. Only use a trusted HTTPS server outside local tests. The API key and site select the environment. Use a sandbox for testing.

From the repository root in PowerShell, with the three environment variables set:

```powershell
@{
    'Maxio:ApiKey' = $env:MAXIO_API_KEY
    'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
    'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

Use `/swagger` on PublicApi's HTTPS address. POST the demo credentials to `/api/authenticate`, then **Authorize** with `Bearer ` followed by the returned `token`. The Web cookie is not sufficient.

1. `GET /api/subscription-plans` returns `plans` with handles, names, prices in integer cents and renewal intervals. Archived products, products without handles and products requiring a card are excluded.
2. `POST /api/subscriptions` with `{"productHandle":"<handle from plans>"}`. Maxio bills by invoice (`remittance`); no payment details are collected. A new enrollment returns 201. Repeating the same selection returns 200 with the existing subscription, not another invoice. Different handles are independent. This is not a plan-change or reactivation endpoint.
3. `GET /api/my-subscriptions` returns `subscriptions` from Maxio for the signed-in user. Compare the ID, subscribed price, state and `nextBillingDate` with the POST result. The date is Maxio's next assessment (or the current period end when unavailable); it can be null.

Customer references use the Identity user ID, never an email or request-supplied account identifier. Identity has no name fields, so a new billing customer uses a neutral display name and the account email. In-memory Identity regenerates IDs on restart; verify retries in one run. SQL Server deployments use the shared Identity database to serialize enrollment per shopper. No subscription table or migration is required.

The wire contract is `maxio-spec/maxio/openapi.yaml` and its referenced schemas. Run `dotnet test tests/PublicApiIntegrationTests` for offline HTTP contract and concurrency tests; they replace the Maxio HTTP handler.

