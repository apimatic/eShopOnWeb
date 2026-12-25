# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

Use the .NET 10 SDK (the app targets .NET 8) and install the `maxio-advanced-billing` plugin. Infrastructure references its generated SDK in place. If the plugin isn't at `../marketplace/plugins/maxio-advanced-billing` relative to the repository root, set the `MaxioSdkRoot` environment variable to the absolute path to the plugin's `sdk/dotnet` directory before restoring, building or testing. CI needs the same prerequisite.

From the repository root, import sandbox settings into PublicApi user-secrets (PowerShell):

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

The optional `Maxio:BaseUrl` overrides subdomain resolution, including any path prefix. Use HTTPS (HTTP only on loopback). Non-production hosts require a test site. Use a deployment secret provider for production and restart after rotation. Do not deploy the reference app's demo signing key or seeded credentials to production.

### Verify in Swagger

1. Open `/swagger` on PublicApi's HTTPS address. `POST /api/authenticate` with `{"username":"demouser@microsoft.com","password":"Pass@word1"}`. Use **Authorize** with `Bearer ` followed by `token`. Only current bearer tokens identify the billing account; Web cookies are not accepted.
2. `GET /api/subscription-plans` returns the configured family's eligible recurring plans. Check `isPartial` is false. Prices are integer cents with currency and interval. Copy a `productHandle`.
3. `POST /api/subscriptions` with `{"productHandle":"<returned handle>"}`. Signup is invoiced, not a card charge. Check `subscription` for the actual recurring price, currency, state and `nextBillingDate` (the provider's next assessment, nullable). A new subscription returns 201. Repeat the request: 200 with the same ID. A different handle requests a separate subscription, not a switch. A previous enrollment is reused even if it has ended.
4. `GET /api/my-subscriptions` reads current Maxio data. A 202 on POST means processing or reconciliation is pending: poll this GET, not checkout. Requests with an unknown outcome are rechecked by the host without automatically resending a possibly committed write. Monitor unresolved claims; inspect provider records before intervening.

The Catalog database stores only coordination records, not prices or account state. Its billing migration provides durable duplicate protection with SQL Server. The in-memory demo forgets local claims on restart; stable demo IDs let Maxio find already-visible enrollments, but not unseen in-flight writes. The two seeded users have no personal names, so billing uses neutral account labels and the Identity email.

Run `dotnet test eShopOnWeb.sln` without an inherited `ASPNETCORE_URLS` (otherwise unrelated HTTP tests can redirect). The billing tests use a stub transport, not the sandbox.

