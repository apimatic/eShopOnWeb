# Subscription billing in PublicApi

Subscriptions run alongside basket checkout. Maxio owns the plans, subscriptions, prices and billing dates. Signups use **invoice collection**, not a card charge. Only plans in the configured family that don't require a card or shipping address are offered. The app does not collect payment or mark invoices paid.

## Run a sandbox check

Use the .NET 10 SDK (the plugin builds with C# 14) and ASP.NET Core 8 runtime. The SDK project is supplied by the **maxio-advanced-billing** plugin, not NuGet. The default path assumes the marketplace is beside this checkout. On other machines and CI set the `MaxioSdkProject` environment variable to the absolute path of `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` in the plugin before building.

PublicApi reads `Maxio:ApiKey`, `Maxio:Subdomain` and `Maxio:ProductFamilyHandle` from configuration, including Development user-secrets. If absent, they fall back to `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN` and `MAXIO_DEFAULT_PRODUCT_FAMILY` respectively. Optional `Maxio:BaseUrl` replaces the SDK base address verbatim; use only a trusted HTTPS destination, or HTTP loopback for testing. It receives the API credentials. Restart after changes. Use the assigned sandbox credentials, not live credentials. Development and testing require the site to identify itself as a test site before signup.

From the repository root in PowerShell:

```powershell
$env:UseOnlyInMemoryDatabase = 'true'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

In another PowerShell terminal, use the HTTPS address printed by PublicApi:

```powershell
$api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
$login = @{username='demouser@microsoft.com'; password='Pass@word1'} | ConvertTo-Json
$auth = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body $login
$headers = @{Authorization="Bearer $($auth.token)"}
$plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
$plans | Format-Table
$handle = Read-Host 'Choose an offered handle'
$body = @{productHandle=$handle} | ConvertTo-Json
Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers -ContentType application/json -Body $body | ConvertTo-Json -Depth 5
Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
```

A new enrollment returns **201**, an existing enrollment **200**. Repeat the POST and check the ID is unchanged. **202** means a write may still be in progress; check the account URL in `Location` and its `pending` flag. A customer-only recovery does not automatically start a new subscription. After it settles, submit the selected plan again. An empty or malformed selection returns **400**; a plan not offered or a refused signup returns **422**. All three endpoints require a bearer token. Account results include non-active states. Prices are integer cents, and `nextBillingDate` is the provider's next assessment, possibly null.

## Persistence and operations

- One enrollment per Identity user, family and plan handle. Selecting a different plan creates a separate subscription, not a migration. Cancellation does not automatically permit re-enrollment. Never reuse a product handle for an unrelated offering.
- Use a shared SQL Server catalog database in production. The `AddBillingClaims` migration is part of the existing `CatalogContext` migrations. In-memory mode is single-process and loses outstanding claims on restart. The seeded in-memory accounts have stable IDs so confirmed subscriptions can be rediscovered. Keep site and override settings stable: they scope the billing references.
- A pending claim is persisted **before** each create. Reconciliation reads provider state after a lost reply, at startup and periodically. Unresolved claims are not automatically deleted or resent. Investigate aged pending claims against the provider before manual resolution. Monitor `eShop.Billing` metrics `billing.pending.age` and `billing.recovered` and the recovery error log. Do not enable POST retries on an intervening proxy.
- Replace the reference app's demo credentials and sample JWT signing key before production deployment. Do not log request bodies, credentials or provider responses.
- Automated tests use a fake transport, not the sandbox. Run `dotnet test eShopOnWeb.sln` with `ASPNETCORE_URLS` unset to keep external HTTPS redirects out of the in-process test servers.
