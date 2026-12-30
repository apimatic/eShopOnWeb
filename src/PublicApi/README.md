# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi serves the Maxio plan catalog and account subscriptions over JWT. Each shopper can enroll once per plan handle, and replaying a subscription request returns the existing enrollment. Maxio creates the subscription using the site's invoicing method. The API returns its recurring price in cents, currency, state, and next collection date. A missing next collection date is returned as null.

### Run against the sandbox

The build references the .NET 10 SDK source bundled with the Maxio Advanced Billing plugin. If the plugin is installed at a different location, set the `MaxioSdkProject` environment variable to the full path of its `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`. PublicApi targets .NET 8.

From the repository root, load the sandbox configuration into PublicApi user-secrets. Use the supplied sandbox environment variables.

```powershell
@{
    'Maxio:ApiKey' = $env:MAXIO_API_KEY
    'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
    'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json -Compress | dotnet user-secrets --project src/PublicApi set

dotnet dev-certs https --check --trust
$env:UseOnlyInMemoryDatabase = 'true'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

When configured, `Maxio:BaseUrl` overrides the address derived from the subdomain. Outside Development, set a private `Authentication:JwtSigningKey` of at least 32 bytes for PublicApi and for Web when it issues tokens for PublicApi.

1. Open `/swagger` at the PublicApi HTTPS address shown at startup.
2. Send `{"username":"demouser@microsoft.com","password":"Pass@word1"}` to `POST /api/authenticate`. Copy the returned token into Swagger's **Authorize** dialog as `Bearer <token>`.
3. Call `GET /api/subscription-plans` and find `eshop-pro` at 29,900 USD cents per month and `basic-plan` at 2,900 USD cents per month.
4. Send `{"planHandle":"eshop-pro"}` to `POST /api/subscriptions`. A new enrollment returns `201`. Repeat the request and compare the ID on the `200` response.
5. Call `GET /api/my-subscriptions` and confirm the same enrollment ID, state, price, and billing date.

SQL deployments use the existing Identity database and the `AddBillingWriteClaims` migration. The in-memory Identity database recreates the seeded shoppers and write claims on restart. If a write's outcome is unclear, PublicApi returns `503` while the claim blocks another send. Repeating the request checks Maxio by reference. If the outcome remains unknown, an operator can use the claim's reference to verify the write in Maxio before clearing the claim.
