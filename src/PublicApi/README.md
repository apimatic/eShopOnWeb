# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

Use the .NET 10 SDK. Infrastructure references the installed `maxio-advanced-billing` plugin's generated project, not a NuGet package. On other workstations and CI install the plugin and, if it is not in the sibling `marketplace/plugins` directory, set the `MaxioSdkProject` environment variable to the absolute path to `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` inside it before restore/build.

For local development, run this from the repository root in PowerShell. This imports sandbox credentials into PublicApi user-secrets without putting values on the command line. Only use credentials belonging to the sandbox.

```powershell
@{
  'Maxio:ApiKey'              = $env:MAXIO_API_KEY
  'Maxio:Subdomain'           = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

By default the SDK targets the configured US site. `Maxio:BaseUrl` optionally replaces the API base verbatim, including a path prefix. Use a trusted HTTPS address (HTTP allowed for loopback test servers). Never point real credentials at a stub. PublicApi validates configuration at startup; restart after changes. In production supply the same keys through protected configuration, use durable Identity and Catalog databases and apply the `AddBillingClaims` migration. Replace the reference app's demo accounts and static JWT signing key before a public deployment.

### Verify with Swagger

1. Go to `/swagger` on the PublicApi HTTPS origin. `POST /api/authenticate` with the seeded shopper username and password. In **Authorize** enter `Bearer ` followed by the returned token. Use a fresh token with the Identity user ID, not a Web cookie.
2. `GET /api/subscription-plans` lists eligible plans, their recurring price in cents, and interval. Copy a `productHandle` from `plans`.
3. `POST /api/subscriptions` with only `{"productHandle":"<copied handle>"}`. This creates a real sandbox subscription with **invoice/remittance** collection, not an automatic card payment. The customer's email comes from Identity; since there are no personal name fields, the display name is `eShop Shopper`.
4. Repeat the POST and call `GET /api/my-subscriptions`. Compare the returned `id`, `planName`, `priceInCents`, `currency`, `state` and `nextBillingDate`. The date is the next assessment including retries; `currentPeriodEndsAt` is separate. Both can be null. The account reads live Maxio data.

One enrollment per user/family/handle; terminating and re-enrolling is not supported. A duplicate returns the current record. HTTP 202 means confirmation is pending, **not** proof of enrollment. Check the account again. Pending writes are reconciled by reference, never automatically resent. If a customer alone was confirmed, repeat the same plan selection to finish signup. For persistently unconfirmed claims, investigate the provider record before any manual intervention. In-memory mode loses the claims and recreates demo Identity IDs at restart; keep one process running for the whole exercise.

Automated tests use a stub transport, not the sandbox. If the shell defines `ASPNETCORE_URLS`, remove it in the test shell before `dotnet test eShopOnWeb.sln` to avoid redirecting the in-process test clients.

