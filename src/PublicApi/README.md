# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscriptions (Maxio Advanced Billing)

Use a sandbox site with a product family containing card-optional plans. PublicApi binds `Maxio:ApiKey`, `Maxio:Subdomain` and `Maxio:ProductFamilyHandle` from configuration, with fallbacks to `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN` and `MAXIO_DEFAULT_PRODUCT_FAMILY`. The optional `Maxio:BaseUrl` overrides the derived site address, including any path prefix. Use HTTPS (HTTP is permitted only for a loopback test server). The site, not an environment label, determines whether billing is live. Keep credentials out of appsettings and launch profiles.

From the repository root in PowerShell, with the sandbox variables set, import development secrets and run the API:

```powershell
@{
    'Maxio:ApiKey' = $env:MAXIO_API_KEY
    'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
    'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
    'MAXIO_ENVIRONMENT' = $env:MAXIO_ENVIRONMENT
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

In the API's Swagger UI:

1. `POST /api/authenticate` with `username` set to `demouser@microsoft.com` and `password` set to the demo `DEFAULT_PASSWORD` in `src/ApplicationCore/Constants/AuthorizationConstants.cs`. Use **Authorize** with `Bearer ` followed by the returned `token`. The Web cookie is not accepted.
2. `GET /api/subscription-plans` returns `plans` with handles, recurring prices in integer cents and billing intervals. Pick a handle from the configured family.
3. `POST /api/subscriptions` with `{"productHandle":"<selected handle>"}`. Expect `201` for a new enrollment or `200` with the same subscription for a repeat. The response includes the subscribed price, current state, currency and nullable `nextBillingAt`. Signup uses remittance (invoice collection), not automatic card charging.
4. `GET /api/my-subscriptions` reads `subscriptions` from Maxio for the signed-in user. A new account starts with an empty list. Sign in as the other demo account to verify isolation.

The JWT identifies an Identity user, whose stable ID forms the Maxio [customer reference](https://ahshaikh.mintlify.app/api-reference/customers/create-customer). Maxio is the source of truth; no local subscription table is required. In-memory identity data is recreated on restart, so demo users receive new IDs and cannot see their old sandbox enrollments. Use persistent Identity storage and replace the reference application's demo JWT signing key and accounts before deploying.

Signup checks customer subscriptions before writing and uses [duplicate prevention](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention) across instances. A failed write is reconciled by reading Maxio, not by automatically retrying the charge. If billing is unavailable or signup is still processing, check the account before retrying. Run `dotnet test tests/PublicApiIntegrationTests` for offline HTTP contract tests.

