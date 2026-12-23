# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

The subscription endpoints require a PublicApi bearer token. Plans come from the configured Maxio product family; archived products and products requiring a card are excluded. Prices are in cents in the site's currency. Plan responses also expose the billing interval, trial and setup fee. Signups use Maxio's `remittance` collection for relationship-invoicing sites and `invoice` for legacy sites: the customer must pay the resulting invoice separately. No card is collected by this API.

### Verify locally (PowerShell)

The Maxio settings are already loaded into PublicApi's user-secrets on this machine. To reload them from the supplied environment without putting their values in the repository:

```powershell
dotnet user-secrets set 'Maxio:ApiKey' $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set 'Maxio:Subdomain' $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set 'Maxio:ProductFamilyHandle' $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
```

`Maxio:BaseUrl` is optional; when present it replaces the derived `https://{subdomain}.chargify.com` base URL. Use the sandbox for testing, and confirm the Maxio site's `test` flag is true. Start the API from the repository root:

```powershell
$env:DOTNET_ROLL_FORWARD = 'Major'
$env:UseOnlyInMemoryDatabase = 'true'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

In another PowerShell window, sign in with the development-only seeded account and call the endpoints:

```powershell
$base = 'https://localhost:54823'
$login = @{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json
$auth = Invoke-RestMethod -Method Post -Uri "$base/api/authenticate" -ContentType 'application/json' -Body $login
$headers = @{ Authorization = "Bearer $($auth.token)" }
Invoke-RestMethod -Uri "$base/api/subscription-plans" -Headers $headers
$body = @{ productHandle = 'eshop-pro' } | ConvertTo-Json
Invoke-RestMethod -Method Post -Uri "$base/api/subscriptions" -Headers $headers -ContentType 'application/json' -Body $body
Invoke-RestMethod -Uri "$base/api/my-subscriptions" -Headers $headers
```

Repeat the POST to see the same subscription ID; use `basic-plan` for the alternate plan. The result shows the Maxio state, recurring price, currency, collection method and next scheduled billing date. In-memory identity and enrollment data disappear on restart; restarting creates new demo user IDs and therefore new Maxio customers.

### Deployment and recovery

Bind `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, and optional `Maxio:BaseUrl` through .NET configuration or a secret store. Never commit the API key. Configure the same private `Jwt:Key` (at least 32 UTF-8 bytes) for PublicApi and Web wherever both issue tokens; the built-in sample key is allowed only in Development. Demo accounts are now created only in Development. Existing installations must remove or secure any previously seeded demo accounts. The rest of the reference application's security and dependency configuration should also be reviewed before deployment.

Use the shared SQL Server identity database in deployment. Its startup migration creates `SubscriptionEnrollments`, with a unique user/plan reservation across application instances. The reservation permits one signup for each user and plan, including after cancellation; it does not mirror the Maxio subscription. On an uncertain create outcome, a repeated POST looks up the saved reference and returns 409 while it cannot be found, without submitting another signup. An operator should investigate the reference in Maxio and application records; never delete a reservation or retry a create while an earlier request could still complete. Once the upstream outcome is conclusively known, reconcile the reservation before allowing a new attempt. The in-memory provider is suitable only for local demonstrations and does not provide durable or cross-process deduplication.

