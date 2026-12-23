# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi uses Maxio Advanced Billing for the catalog, customers and subscriptions. Subscription requests never create basket items or orders. All three routes require a PublicApi bearer token.

| Method and route | Result |
| --- | --- |
| `GET /api/subscription-plans` | `plans` contains unarchived products with handles from the configured family that can be ordered without a card. Prices are in integer cents in the site's currency. |
| `POST /api/subscriptions` | Send only `{"productHandle":"<handle from plans>"}`. Returns `201` for a new subscription or `200` for an existing enrollment. |
| `GET /api/my-subscriptions` | `subscriptions` contains the caller's current Maxio records in this family. A shopper without a customer record receives an empty list. |

The signup response contains `subscription.id`, `subscription.plan`, `subscription.state` and `subscription.nextBillingAt`. The account list uses the same fields. The recurring price comes from the subscription's product version when available. The timestamp is Maxio's next assessment, including any rescheduled collection attempt, and can be null. A subscription does not imply an invoice has been paid.

### Configuration

Development uses the PublicApi user-secrets store. To initialize it in a fresh clone, pipe the supplied sandbox variables directly to the CLI from the repository root in PowerShell.

```powershell
@{
    'Maxio:ApiKey' = $env:MAXIO_API_KEY
    'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
    'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

The `Maxio` configuration section takes precedence over the three environment aliases. By default, requests go to `https://{subdomain}.chargify.com`. Use `Maxio:BaseUrl` (environment variable `Maxio__BaseUrl`) to override the API base, including an optional path prefix. Use a trusted HTTPS destination for credentials. The site's API key and base address select the site. No additional environment selector is required.

### Verify against the sandbox

1. Start PublicApi from the repository root. Keep the process running during the check.

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In a second PowerShell window, authenticate and list plans using the HTTPS port of the PublicApi profile.

   ```powershell
   $api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
   $login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($login.token)" }
   $plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
   $plans | Format-Table
   ```

3. Select the demo Pro plan or another returned handle. This creates a real sandbox subscription with manual invoice collection. Repeating the same request should return the same ID.

   ```powershell
   $body = @{ productHandle = 'eshop-pro' } | ConvertTo-Json
   1..2 | ForEach-Object {
       $r = Invoke-WebRequest "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body
       $r.StatusCode
       $r.Content
   }
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
   ```

Missing or invalid bearer tokens return `401`. Malformed requests return `400`, unavailable plans return `404`, and rejected enrollments return `422`. For `502`, `503` or `504`, check the account before retrying. Provider error bodies stay private.

### Identity and retries

The JWT name identifier selects the Identity account. Its immutable ID forms the Maxio customer reference. The account provides the email. Since the sample has no name fields, new customers use “eShop Shopper” for Maxio's required first and last names. In-memory Identity creates new IDs on restart. Old sandbox subscriptions remain in Maxio and belong to the previous IDs. Use persistent Identity storage to retain the association.

Enrollment is serialized per shopper with a SQL Server application lock or process-local semaphores in memory. PublicApi looks up the unique customer reference, checks that customer's subscriptions, then creates at most one enrollment per product handle. Different handles can coexist. A repeat request returns the recorded state even for a canceled subscription. Reactivation and plan changes are separate operations. On an ambiguous write failure the service reads back from Maxio before reporting failure. It never automatically repeats the write.

Run `dotnet test tests/PublicApiIntegrationTests` for isolated HTTP tests using a simulated billing service. The sample's built-in signing key and demo credentials are for local development. Replace them before a production deployment.

### Maxio contracts

The HTTP adapter follows Maxio's [official .NET SDK](https://github.com/maxio-com/ab-dotnet-sdk/tree/75cfa27875553be321a6a033c4b2b7bc2cad89ad), including the generated controller paths and JSON models. See [site settings](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/sites.md#read-site), [family handle and pagination](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/list-products-for-product-family-input.md), [customer reference lookup and subscription listing](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/customers.md), [subscription creation](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/subscriptions.md#create-subscription), [subscription fields](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/subscription.md) and [payment collection](https://docs.maxio.com/billing/subscriptions/configuration/creating-subscriptions/create-a-subscription).

