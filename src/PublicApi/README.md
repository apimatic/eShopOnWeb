# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

# Subscription billing

PublicApi uses the installed Maxio Advanced Billing plugin SDK. Its project reference defaults
to the plugin cache next to this repository; on another machine pass
`-p:MaxioSdkProject=<path-to-MaxioAdvancedBilling.csproj>` to restore/build/run.

Configure the sandbox in PublicApi user-secrets (the environment variables contain the
credentials, never paste them into repository files):

```powershell
dotnet user-secrets set Maxio:ApiKey $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set Maxio:Subdomain $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set Maxio:ProductFamilyHandle $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
```

`Maxio:BaseUrl` optionally overrides the SDK's base URL verbatim. Use a sandbox site or
sandbox override for testing. The SDK does not have a separate sandbox environment switch.

JWT signing now requires a secret `Jwt:SigningKey` of at least 32 UTF-8 bytes. Configure
the same randomly generated key in PublicApi and Web user-secrets (or their production
secret stores). A new key invalidates existing tokens. Development user-secrets have already
been populated on this machine.

To verify in PowerShell from the repository root:

1. Set `$env:UseOnlyInMemoryDatabase = 'true'` and `$env:DOTNET_ROLL_FORWARD = 'Major'`;
   start `dotnet run --project src/PublicApi --launch-profile PublicApi`.
2. Open the HTTPS Swagger URL printed by the host. Call `POST /api/authenticate` using the
   seeded demo account (`demouser@microsoft.com` and the password in
   `AuthorizationConstants.DEFAULT_PASSWORD`), and authorize Swagger with its bearer token.
3. Call `GET /api/subscription-plans`, then `POST /api/subscriptions` with
   `{"productHandle":"eshop-pro"}`. Call it again and check that the same ID is returned.
4. Call `GET /api/my-subscriptions` and check the plan, price, state and next billing date.

Enrollment uses remittance collection and creates a Maxio invoice without a card; payment
is not automatically collected. A concurrent or ambiguous request can return 409 while
reconciliation is pending. A later subscription or account read reconciles by the recorded
provider reference; if the provider cannot confirm it, an operator must investigate the
claim before releasing it. No automatic retry may create a second write.

The identity database migration creates durable billing claims for SQL Server. The in-memory
database is for development only: users and claims disappear at restart, so duplicate
prevention does not survive a restart. Provider credentials are captured by the singleton
client; restart the host after rotating them.
