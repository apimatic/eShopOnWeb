# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscriptions

Use a Maxio test site. From the repository root in PowerShell, import its settings once into the PublicApi development secret store.

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

The default server follows [Maxio's OpenAPI contract](../../maxio-spec/maxio/openapi.yaml). For an alternate server, set `Maxio:BaseUrl` to the complete trusted API base URL, including any path prefix. The override takes precedence over the subdomain. Use HTTPS for credentials. For deployments, supply the same four configuration keys through a secure configuration provider.

### Verify in the sandbox

1. Start PublicApi with the assigned launch profile. The development profile loads user-secrets.

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In a second PowerShell window, authenticate and browse the configured product family.

   ```powershell
   $api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
   $login = @{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json
   $token = (Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body $login).token
   $headers = @{ Authorization = "Bearer $token" }
   (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans | Format-Table
   ```

3. Choose a listed handle. This creates a recurring sandbox subscription and invoices its balance. Repeat the POST to check that both responses have the same subscription ID.

   ```powershell
   $body = @{ productHandle = 'eshop-pro' } | ConvertTo-Json
   1..2 | ForEach-Object {
     $result = Invoke-WebRequest "$api/subscriptions" -Method Post -Headers $headers -ContentType application/json -Body $body
     $result.StatusCode
     $result.Content
   }
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
   ```

Expect `201` on creation and `200` for an existing enrollment. Check the plan, integer price in cents, currency, interval, state and `nextBillingAt`. This timestamp is Maxio's next assessment, falling back to the current period end. It can be null. Missing bearer tokens return `401`, invalid bodies return `400`, unavailable handles return `404`, and billing validation failures return `422`.

### How enrollment works

- The API lists non-archived plans with a handle that require neither a card nor a shipping address. The shopper supplies only the product handle. Maxio uses remittance for relationship invoicing and invoice collection on legacy sites. An active enrollment does not imply payment.
- The JWT identifies an Identity user. The customer reference is `eshop-{Identity user ID}`. Identity supplies the email but stores no personal names, so the required Maxio name fields use “eShop Shopper”. Maxio stores the account history. In-memory Identity creates fresh user IDs on restart, so run the whole check in one session. A persistent Identity database preserves that association.
- One shopper can have different plans. Repeating a plan returns its existing enrollment unless it ended. Requests for the same shopper serialize in process with in-memory Identity or via a SQL Server application lock shared by API instances. After a write failure the API checks Maxio again before reporting an error. If a request times out, check the account before retrying.
- Run `dotnet test tests/PublicApiIntegrationTests` to exercise the endpoints with a simulated HTTP handler and no Maxio traffic.

