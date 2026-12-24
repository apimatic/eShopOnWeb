# Subscriptions in PublicApi

The three `/api` routes require a PublicApi bearer token, not the storefront cookie. Maxio is authoritative for plans and subscription state. No basket, order, card data, local billing table or migration is involved.

## Local sandbox setup (PowerShell, repository root)

Use only credentials for a **test site**. `MAXIO_ENVIRONMENT` is not a sandbox switch. Import the three supplied environment variables into the PublicApi development secret store, not into the repository. Skip the import if already configured.

```powershell
$env:DOTNET_ROLL_FORWARD = 'Major' # when running net8.0 with only the newer runtime installed
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
```

Optional `Maxio:BaseUrl` replaces the derived site URL, including any path prefix. Use only a trusted HTTPS endpoint (HTTP is allowed for loopback tests); it receives the site's credentials. In deployed environments supply the same `Maxio:` keys from a secure configuration provider. Use persistent Identity storage and replace the reference app's demo credentials and JWT signing key before any production deployment.

```powershell
dotnet dev-certs https --check --trust
$env:UseOnlyInMemoryDatabase = 'true'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

## Verify

In a second PowerShell terminal, use the HTTPS URL printed by PublicApi. This example uses its assigned launch-profile port. The POST creates a real sandbox enrollment billed by invoice (remittance), not an automatic card payment.

```powershell
$api = 'https://localhost:56223/api'
$auth = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$headers = @{Authorization = "Bearer $($auth.token)"}
(Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
$body = @{ productHandle = 'eshop-pro' } | ConvertTo-Json
1..2 | ForEach-Object {
  Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType 'application/json' -Body $body | ConvertTo-Json -Depth 5
}
Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
```

- Choose a handle returned by the first GET. Missing, unknown, archived and out-of-family plans return `400` without enrollment. Each plan includes its recurring price in integer cents, interval and interval unit.
- A new subscription returns `201`; a repeat for the same shopper and plan returns `200` with the same ID. Confirm one entry with the same plan, price, state and `nextBillingAt` (offset timestamp, nullable) in the account. A different plan is a separate subscription, not a plan change.
- Maxio customer references use the Identity user ID from the JWT, **not** email. Since Identity does not collect personal names, the customer display name is `eShop Shopper`. In-memory restarts create new Identity IDs: authenticate again; earlier subscriptions remain in Maxio under the previous IDs. Use a persistent Identity database for continuity.
- Enrollment serializes local double-clicks, checks existing subscriptions, and sends stable `uniqueness_token` values for Maxio's 60-minute duplicate window across instances. Ambiguous writes are reconciled by reading, not blindly posting again. If confirmation fails, check the account before retrying. Provider throttling temporarily pauses requests; downstream failures return sanitized errors.

Stop the host with Ctrl+C. Run `dotnet test tests/PublicApiIntegrationTests` to test the API without contacting Maxio.

Maxio Billing API references: [family products](https://ahshaikh.mintlify.app/api-reference/product-families/list-products-for-product-family), [customer reference](https://ahshaikh.mintlify.app/api-reference/customers/read-customer-by-reference), [signup](https://ahshaikh.mintlify.app/api-reference/subscriptions/create-subscription), [duplicate prevention](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention), [customer subscriptions](https://ahshaikh.mintlify.app/api-reference/customers/list-customer-subscriptions).
