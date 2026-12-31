# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscription billing

PublicApi uses the Maxio Advanced Billing contract in `maxio-spec/maxio/openapi.yaml`.
All three routes require a PublicApi bearer token. They leave the storefront basket and checkout unchanged.

| Route | Behavior |
| --- | --- |
| `GET /api/subscription-plans` | Returns `plans` from the configured family. The card-free flow excludes archived products, products without handles and products requiring a card. |
| `POST /api/subscriptions` | Accepts only `{"productHandle":"…"}`. Returns the new subscription with 201 or the existing one with 200. A different handle enrolls the shopper in a separate plan. |
| `GET /api/my-subscriptions` | Returns the shopper's product subscriptions in this family, including their current Maxio states. A new shopper gets an empty `subscriptions` array. |

### Local setup

Use a Maxio test site. From the repository root, import the supplied environment variables once in PowerShell.

```powershell
$env:DOTNET_ROLL_FORWARD = 'Major'
@{
    'Maxio:ApiKey'              = $env:MAXIO_API_KEY
    'Maxio:Subdomain'           = $env:MAXIO_SITE_SUBDOMAIN
    'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

The default server is `https://{site}.chargify.com`. Set `Maxio:BaseUrl` only to override it, including
any path prefix. Use a trusted HTTPS destination since it receives the API key. No site or plan IDs are configured.

### Verify on the sandbox

1. Run PublicApi from the repository root.

   ```powershell
   $env:DOTNET_ROLL_FORWARD = 'Major'
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In another PowerShell window, sign in and list the available plans.

   ```powershell
   $api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
   $login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($login.token)" }
   $plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
   $plans | Format-Table
   ```

3. Choose a listed product handle. The example selects Pro on the seeded site. This creates a real sandbox invoice.

   ```powershell
   $body = @{ productHandle = 'eshop-pro' } | ConvertTo-Json
   1..2 | ForEach-Object {
       Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body
   }
   (Invoke-RestMethod "$api/my-subscriptions" -Headers $headers).subscriptions | ConvertTo-Json -Depth 4
   ```

   Both POSTs should show the same ID. Check that it appears once with its plan, recurring price in cents,
   currency, state and next billing timestamp. A different shopper should have a separate list.

### How enrollment works

* PublicApi resolves the signed-in Identity account and uses its ID in a unique Maxio customer reference.
  The app supplies the account email and the placeholder name “eShop Shopper” because Identity has no name fields.
  In-memory Identity generates new IDs on restart. Reauthenticate and perform the whole check within one run.
* Maxio issues recurring invoices for manual payment (`remittance`). An active subscription does not confirm payment.
  The account view uses the subscription's recurring price and next assessment time, falling back to
  the product price and current period end when necessary. The next date can be null.
* A per-customer lock covers lookup and creation. SQL Server deployments share a transaction-owned
  application lock. The in-memory demo uses process-local locks. After a failed write, the service reads
  Maxio again to reconcile the result. A conflicting terminated or migrated reference returns 409.
* Run `dotnet test tests/PublicApiIntegrationTests` for the offline suite. It replaces Maxio with an in-process
  HTTP handler and exercises JWT authorization, concurrency, account isolation and provider failures.

