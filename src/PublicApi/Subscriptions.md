# Maxio subscriptions

PublicApi reads the catalog and account state from Maxio Advanced Billing. All three endpoints require a PublicApi bearer token, not a Web cookie or an administrator role. No order or basket is involved.

## Run against a sandbox

From the repository root in PowerShell, import the sandbox settings into the **PublicApi** development user-secrets store once:

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

The default host is `https://{subdomain}.chargify.com`. Maxio test sites have their own subdomains and keys; `MAXIO_ENVIRONMENT` does not select a sandbox. Optional `Maxio:BaseUrl` overrides host derivation and preserves a path prefix. Use HTTPS (HTTP allowed for loopback testing only). Only point it at a trusted server: it receives the API key.

```powershell
$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

In another PowerShell terminal use the HTTPS URL printed by PublicApi. Keep the server running for the entire test. **The POST creates an actual recurring sandbox subscription and invoice.**

```powershell
$api = 'https://localhost:55483/api'
$login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$headers = @{ Authorization = "Bearer $($login.token)" }
$plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
$plans | Format-Table
$plan = $plans | Where-Object name -eq 'Pro Plan' | Select-Object -First 1
$body = @{ productHandle = $plan.handle } | ConvertTo-Json
1..2 | ForEach-Object {
  Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body | ConvertTo-Json -Depth 5
}
Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
```

On another catalog select any returned handle. The first POST returns **201**; repeats return **200** with the same subscription ID. A different product handle enrolls separately. `my-subscriptions` shows the current Maxio state, subscribed price in cents, currency, interval and next assessment timestamp (period end if the assessment is absent). A new shopper gets an empty list. No customer is created by GET.

- **400**: missing/blank handle or malformed JSON. **401**: absent/invalid bearer token. **404**: not an available plan in the configured family. **409**: an existing reference no longer matches the requested plan. **422**: missing email or declined enrollment. **502/503**: provider response/configuration or availability failure. Retrying the same handle is safe.
- A customer reference derives from the Identity user ID, never client input or mutable email. Identity has no first/last names, so the required billing names use a generic shopper label. Maxio's site-unique subscription reference derives from customer and product. This is one enrollment per user/handle, not a reactivation or plan switch. In-memory Identity re-creates users with new IDs after restart; use persistent Identity for durable ownership.
- Only non-archived plans that do not require card or address capture are offered. Paid cardless enrollment uses **remittance** on a Relationship Invoicing site: the customer pays invoices manually. `active` does not mean paid. This integration does not capture payment details.
- `dotnet test tests/PublicApiIntegrationTests` uses a fake HTTP transport; it does not write to Maxio.

## Contract references

Maxio's [.NET SDK](https://github.com/maxio-com/ab-dotnet-sdk) documents [family products](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/list-products-for-product-family-input.md), [customer references and subscriptions](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/customers.md), [subscription creation and lookup](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/subscriptions.md) and [price and assessment dates](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/subscription.md). See also [cardless invoicing](https://docs.maxio.com/getting-started/quick-start-guides/new-user-signups/create-subscriptions-inside-advanced-billing) and [reference uniqueness](https://docs.maxio.com/configuration/importing/import-advanced-billing-subscriptions).
