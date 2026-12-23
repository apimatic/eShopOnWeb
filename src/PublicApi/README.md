# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi uses Maxio Advanced Billing for subscription plans, enrollment, and account history. Enrollments use Maxio's remittance collection method, which creates an invoice without capturing a card. The API allows one enrollment per account and plan handle. During concurrent or unconfirmed enrollment, a request can return `409`. Replaying a confirmed enrollment returns the same subscription with `200`.

### Build and configure

- Build with the .NET 10 SDK and run on the ASP.NET Core 8 runtime. The project references the SDK bundled with the Maxio Advanced Billing plugin. If the plugin is installed elsewhere, set `MaxioAdvancedBillingSdkRoot` to its `sdk/dotnet` directory before building.
- The three supplied Maxio environment variables can be imported into local .NET user-secrets with the PowerShell below. Development automatically loads the PublicApi user-secrets. `Maxio:BaseUrl` optionally supplies the API base address, including any path prefix.
- When billing is configured outside Development, supply `Authentication:SigningKey` through your deployment's secret provider. Use at least 32 bytes of random key material and share it across PublicApi replicas. Development generates a key at startup when this setting is absent. Get a fresh PublicApi JWT after restarting.
- Use the existing SQL Server Identity database for durable write claims. The Identity migration adds the claim table. In-memory mode resets both users and write claims on restart, so the new demo identity starts with an empty account view. Provider subscriptions created by a previous demo identity remain in Maxio.

```powershell
@{
    'Maxio:ApiKey' = $env:MAXIO_API_KEY
    'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
    'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
```

### Verify with the sandbox

1. Check the certificate with `dotnet dev-certs https --check --trust`. Set `$env:UseOnlyInMemoryDatabase = 'true'` and `$env:DOTNET_ROLL_FORWARD = 'Major'`. From the repo root run `dotnet run --project src/PublicApi --launch-profile PublicApi` on the assigned port block.
2. Open `/swagger` on the PublicApi HTTPS address. Call `POST /api/authenticate` as `demouser@microsoft.com` with the sample password `Pass@word1`. In Swagger's **Authorize** dialog, enter `Bearer ` followed by the returned token.
3. Call `GET /api/subscription-plans`. Confirm the seeded Basic and Pro plans are listed at 2,900 and 29,900 cents per month.
4. Call `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}`. Check for `201` with the plan, price, currency, state, and next billing date. Repeat the request and check that `200` returns the same subscription ID.
5. Call `GET /api/my-subscriptions` and confirm the same ID and current billing details appear once.

The regression tests use the bundled SDK with an in-process HTTP stub.

```powershell
dotnet test tests/PublicApiIntegrationTests --filter FullyQualifiedName~SubscriptionFlowTests
```

