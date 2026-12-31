# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Recurring subscriptions

These routes require a PublicApi bearer token. They operate independently of the basket and orders.

| Request | Response |
| --- | --- |
| `GET /api/subscription-plans` | `plans` lists unarchived, card-optional products in the configured family with their handle, name, recurring price in cents, site currency, interval and interval unit. |
| `POST /api/subscriptions` | Send only `{"productHandle":"<handle returned by plans>"}`. The response contains `subscription` with its ID, plan, state and next billing date. A new enrollment returns 201. A replay returns 200. |
| `GET /api/my-subscriptions` | `subscriptions` contains the caller's current Maxio records for this family. A shopper without a Maxio customer gets an empty list. |

The API resolves the Identity account from the JWT and sends the account email to Maxio. Identity has no first or last name fields, so the required billing display name is “eShop Shopper”. Billing uses **remittance** on sites with Relationship Invoicing. Maxio issues recurring invoices for manual payment. No card is collected or charged. The subscription price reflects the subscribed version. `nextBillingDate` is Maxio's `next_assessment_at` with its UTC offset and can be null if no assessment is scheduled.

Customer references use the Identity ID. The API serializes enrollment per shopper within a process, checks customer subscriptions before writing and sends a stable subscription reference per shopper and handle. On a creation conflict it reads back the matching record. Repeating a handle returns the existing enrollment even if it has ended. Reactivation and plan changes are separate operations outside these routes. After a timeout or gateway error, check the account before retrying. There is no automatic retry of a write.

### Sandbox setup

For a new development machine, use PowerShell from the repository root with the sandbox variables supplied by the operator. This writes to PublicApi's .NET user-secrets store. Skip this step if already configured.

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
```

The default API root is `https://{subdomain}.chargify.com`. The optional `Maxio:BaseUrl` replaces the whole root and preserves any path prefix. Use a trusted HTTPS destination because the API key is sent there. For a different hosting region identified by `MAXIO_ENVIRONMENT`, use the corresponding Maxio root. Verify the site is a sandbox before testing. Outside Development, supply the same configuration keys from a secure configuration provider.

### Verify in PowerShell

1. Start PublicApi in one terminal.

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In a second terminal, authenticate and list the live plans. Use the HTTPS port printed by PublicApi if running outside the assigned port block.

   ```powershell
   $api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
   $auth = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($auth.token)" }
   $plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
   $plans | Format-Table
   ```

3. Select the desired plan and enroll twice. Both results should have the same ID and the account should list it once.

   ```powershell
   $plan = $plans | Where-Object name -eq 'Pro Plan'
   $body = @{productHandle = $plan.handle} | ConvertTo-Json
   1..2 | ForEach-Object {
     Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body | ConvertTo-Json -Depth 5
   }
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
   ```

4. Stop the host with Ctrl+C. In-memory Identity generates new demo user IDs on restart. Maxio retains the earlier sandbox records. Use persistent Identity for continuity across runs. Replace the sample JWT signing key and demo credentials before deployment.

Run `dotnet test tests/PublicApiIntegrationTests` for offline checks using a simulated billing HTTP handler.

### Maxio contract

The wire format follows Maxio's [Advanced Billing SDK](https://github.com/maxio-com/ab-dotnet-sdk/tree/11.0.0), including [site currency](https://github.com/maxio-com/ab-dotnet-sdk/blob/11.0.0/doc/controllers/sites.md#read-site), [family lookup by handle and pagination](https://github.com/maxio-com/ab-dotnet-sdk/blob/11.0.0/doc/models/list-products-for-product-family-input.md), [customer references and customer subscriptions](https://github.com/maxio-com/ab-dotnet-sdk/blob/11.0.0/doc/controllers/customers.md), [subscription creation](https://github.com/maxio-com/ab-dotnet-sdk/blob/11.0.0/doc/models/create-subscription.md) and [subscription fields](https://github.com/maxio-com/ab-dotnet-sdk/blob/11.0.0/doc/models/subscription.md).

