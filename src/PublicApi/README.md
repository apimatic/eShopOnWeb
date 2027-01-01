# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi reads plans and account subscriptions from Maxio Advanced Billing. No basket or order is created. Each route requires a PublicApi bearer token.

| Method | Path | Result |
| --- | --- | --- |
| GET | `/api/subscription-plans` | `plans` lists unarchived products with a handle in the configured family that allow signup without a payment profile. |
| POST | `/api/subscriptions` | Send only `{"planHandle":"<handle from plans>"}`. Returns `subscription` with HTTP 201 on creation or 200 on replay. |
| GET | `/api/my-subscriptions` | `subscriptions` shows the caller's current Maxio records in this family. An account without a Maxio customer gets an empty list. |

Prices are integer cents in the indicated currency per `interval` and `intervalUnit`. The next billing date is Maxio's next assessment, falling back to the end of the current period. It can be null. Billing is by invoice with manual payment collection. Enrollment does not capture funds.

### Run against a sandbox

From the repository root in PowerShell, import credentials once per development machine or when switching sites. Use the environment of the intended sandbox. Development automatically loads PublicApi's user-secrets.

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
```

An optional `Maxio:BaseUrl` replaces the derived site address, including any path prefix. Use HTTPS or loopback HTTP for local tests. Only point it at a trusted server because it receives the API key. Keep all four settings outside source control.

1. Start PublicApi with its assigned launch profile.

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In a second PowerShell window at the repository root, authenticate and list the plans.

   ```powershell
   $profileUrl = (Get-Content src/PublicApi/Properties/launchSettings.json -Raw | ConvertFrom-Json).profiles.PublicApi.applicationUrl
   $api = $profileUrl.Split(';')[0] + '/api'
   $login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($login.token)" }
   $plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
   $plans | Format-Table
   ```

3. Select the displayed handle for the desired plan. This step creates a real sandbox enrollment. Verify that the second POST returns the same ID and the account shows one matching subscription.

   ```powershell
   $body = @{ planHandle = Read-Host 'Plan handle' } | ConvertTo-Json
   1..2 | ForEach-Object {
     Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body | ConvertTo-Json -Depth 5
   }
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
   ```

Stop the host with Ctrl+C. In-memory Identity assigns new IDs on restart. The original subscriptions remain in Maxio, and a newly seeded account has a different customer reference.

### Identity and retries

The JWT carries the Identity user ID. Maxio's unique customer reference is derived from that ID. Email comes from Identity, which has no first or last name fields, so newly created customers use the display name “eShop Shopper”. Requests cannot specify a customer, price, or payment method.

Enrollment is serialized per shopper using an in-process lock for in-memory Identity or a transaction-owned SQL Server application lock for replicas sharing an Identity database. A retry reads Maxio before writing. If a write response is lost, the service reads back the customer or subscription before returning. The same plan always returns its existing record, including a canceled record. Resuming or changing a plan is outside this flow. A different plan creates a separate subscription.

Use `dotnet test tests/PublicApiIntegrationTests` for tests with a simulated billing provider. They make no sandbox writes.

