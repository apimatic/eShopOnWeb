# Subscription billing

These JWT-only endpoints run in PublicApi, independently of the basket and checkout. The HTTP client is a projection of `maxio-spec/maxio/openapi.yaml` and its referenced schemas. Maxio holds the billing records; there is no local copy of prices, balances or subscription status.

## Configure

Use a Maxio Advanced Billing **test site**. PublicApi binds `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle` and optional `Maxio:BaseUrl`. The first three fall back to `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN` and `MAXIO_DEFAULT_PRODUCT_FAMILY`. To populate the development user-secrets store on another machine (PowerShell, repository root):

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

By default the client uses the spec's `https://{site}.chargify.com` server. For another region or a test double, set `Maxio:BaseUrl` (environment: `Maxio__BaseUrl`) to the full trusted API root, including any path prefix. This replaces the template; the client sends Basic credentials to this address. Use HTTPS outside local tests. Do not commit credentials.

## Verify against the sandbox

1. Run `dotnet test tests/PublicApiIntegrationTests` for the offline suite. The subscription tests replace the HTTP handler and never contact Maxio.
2. Start PublicApi in PowerShell:

   ```powershell
   $env:UseOnlyInMemoryDatabase='true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. In a second PowerShell window, use the HTTPS port printed by PublicApi. Obtain a bearer token from the API, not a Web login cookie:

   ```powershell
   $api = 'https://localhost:56023/api'
   $auth = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{Authorization = "Bearer $($auth.token)"}
   $plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
   $plans
   ```

4. Choose a returned handle. **This creates a recurring sandbox invoice**, not a card payment. Run the POST twice: expect `201` then `200` and the same subscription ID. The GET should contain one matching subscription with the Maxio plan, price in cents, currency, interval, state and next billing date.

   ```powershell
   $body = @{planHandle = 'eshop-pro'} | ConvertTo-Json
   1..2 | ForEach-Object {
     (Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body).subscription | ConvertTo-Json
   }
   (Invoke-RestMethod "$api/my-subscriptions" -Headers $headers).subscriptions | ConvertTo-Json
   ```

5. Stop the server with Ctrl+C. In-memory Identity generates **new shopper IDs** when the host restarts. Sandbox records persist, but the recreated demo user is a different customer. Use persistent Identity for continuity.

## Semantics

- Plans come from the configured family by handle, not numeric IDs. Only non-archived products with handles that don't require cards or addresses are offered. Subscription creation uses `payment_collection_method: remittance` for invoice billing. Recurring price is the product price, not an invoice total. The next billing date is `next_assessment_at`, falling back to `current_period_ends_at`, and can be null.
- A customer reference is derived from the Identity user ID, never an email or request field. Identity has no first/last name fields, so signup uses the account email's local part and `Shopper`. Reading an account never creates a customer.
- One enrollment per shopper and plan; an existing subscription returns its current state, including if canceled. Re-enrollment, plan changes and payment collection are separate operations not exposed here. Different plans may coexist. The service serializes per-shopper enrollment (local gates in memory, transaction-owned application locks in the existing SQL Server Identity database), checks Maxio before writing, and reconciles ambiguous writes by reading instead of retrying POSTs.
- Missing/invalid input: `400`; no bearer authentication: `401`; unavailable plan: `404`; rejected enrollment: `422`; invalid provider response: `502`; temporary unavailability: `503`. Check the account after an uncertain outcome. Provider payloads and credentials are not returned to clients.
