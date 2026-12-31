# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscriptions

PublicApi uses Maxio Advanced Billing for the catalog, customers and recurring invoices. The basket and order flows are independent. Each route requires a PublicApi bearer token.

| Method and path | Result |
| --- | --- |
| `GET /api/subscription-plans` | `plans` contains the configured family's unarchived products with handles that allow enrollment without a card. |
| `POST /api/subscriptions` | Send only `{"productHandle":"…"}`. A new enrollment returns 201. A repeat returns 200 with the existing `subscription`. |
| `GET /api/my-subscriptions` | `subscriptions` contains current Maxio records for the caller and family. A shopper without a customer gets an empty list. |

Each subscription includes its ID, plan, state and nullable `nextBillingDate`. The plan includes the recurring price in cents, currency and interval. The date uses Maxio's next assessment, falling back to the period end. The enrolled price can differ from today's catalog price.

### Sandbox setup

From the repository root, import the environment into the development user-secrets store once. Skip this step if the secrets are already loaded.

```powershell
@{
    'Maxio:ApiKey' = $env:MAXIO_API_KEY
    'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
    'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
```

The three environment variables also serve as fallbacks. `MAXIO_ENVIRONMENT` selects regional hosting using the OpenAPI server templates. Optional `Maxio:BaseUrl` (environment variable `Maxio__BaseUrl`) takes precedence over the subdomain and preserves a path prefix. Only configure a trusted address since it receives the API key.

### Verify from PowerShell

1. Start PublicApi in one terminal.

```powershell
$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

2. In a second terminal, use the HTTPS port printed by PublicApi. The assigned profile uses the fourth port of the block.

```powershell
$api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
$login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body (
    @{username='demouser@microsoft.com'; password='Pass@word1'} | ConvertTo-Json)
$headers = @{Authorization="Bearer $($login.token)"}
(Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans | Format-Table
```

3. Choose a listed handle. The following creates a recurring sandbox subscription. Run the POST twice and compare the IDs with the account list.

```powershell
$body = @{productHandle = (Read-Host 'Plan handle')} | ConvertTo-Json
1..2 | ForEach-Object {
    (Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body).subscription
}
(Invoke-RestMethod "$api/my-subscriptions" -Headers $headers).subscriptions | ConvertTo-Json -Depth 4
```

### Billing behavior

- The contract is `maxio-spec/maxio/openapi.yaml` and its referenced schemas. The client uses HTTP Basic authentication, reads site currency and invoicing mode, and pages products by family handle. Cardless subscriptions use remittance on Relationship Invoicing sites and invoice collection on legacy sites.
- The customer reference comes from the Identity account ID. The two in-memory demo IDs are stable across restarts. Identity stores only the email, so new Maxio customers use the display name “eShop Shopper”.
- Enrollment is once per account and product handle. Repeating a request returns the recorded state even for ended subscriptions. It does not reactivate them. A per-account lock serializes concurrent requests, with a SQL Server application lock for replicas sharing an Identity database. In-memory deployments coordinate within one process.
- The service reads Maxio before creating records and reconciles rejected writes. It never automatically retries a POST. After a timeout, check the account and retry the same handle. Invalid input returns 400, rejected enrollment returns 422 and upstream failures return 502, 503 or 504.
- Run `dotnet test tests/PublicApiIntegrationTests` for offline HTTP contract and concurrency tests with a simulated billing handler.

