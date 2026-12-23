# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio Advanced Billing

Subscription billing runs independently of basket checkout. The API reads Maxio on every account request. There is no subscription table, background job, or local copy of the billing state.

### Configuration

| .NET key | Environment fallback | Purpose |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Advanced Billing Basic authentication |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Site on the Chargify API domain |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Family of plans offered by this shop |
| `Maxio:BaseUrl` | `Maxio__BaseUrl` | Optional complete API base address, including any path prefix. Takes precedence over the subdomain. Only use a trusted endpoint. |

The site and API key select the environment. Check that the site is a test site before running a sandbox signup. PublicApi loads user-secrets in Development. To refresh them in PowerShell from the repository root, use the following command.

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
```

### Sandbox walkthrough

1. Start PublicApi from the repository root.

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In another PowerShell window, sign in to PublicApi and list the available plans.

   ```powershell
   $api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
   $login = @{username='demouser@microsoft.com'; password='Pass@word1'} | ConvertTo-Json
   $auth = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body $login
   $headers = @{Authorization="Bearer $($auth.token)"}
   $plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
   $plans | Format-Table
   ```

3. Choose a returned handle. The following example selects Pro from the demo catalog. Run the POST twice. Expect 201 on creation, then 200 with the same subscription ID. Verify the account shows the same plan, recurring price in cents, currency, state and next billing timestamp.

   ```powershell
   $body = @{planHandle=($plans | Where-Object name -eq 'Pro Plan').handle} | ConvertTo-Json
   Invoke-WebRequest "$api/subscriptions" -Method Post -Headers $headers -ContentType application/json -Body $body |
     Select-Object StatusCode, Content
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
   ```

Use a freshly issued JWT. The Identity user ID in the token determines the customer reference. In-memory Identity assigns new IDs on restart, so perform the walkthrough in one run. Sandbox records remain in Maxio. Use persistent Identity storage for stable account linkage across deployments.

### Behavior and contract

- The plan list uses the configured family handle and excludes archived, handleless and card-required products. The POST accepts only `planHandle`. Maxio supplies the price, billing interval and currency. The subscription price takes precedence over current catalog pricing. The next billing date is Maxio's nullable `next_assessment_at`.
- The customer email comes from Identity. Because the reference app has no personal names, new customers use “eShop Shopper” for the required name fields. Billing is by invoice (remittance on Relationship Invoicing sites). An active enrollment does not imply the invoice has been paid.
- Each shopper can have one current enrollment per plan. Canceled, expired and failed signups permit a new enrollment. Local serialization, stable Maxio references and top-level `uniqueness_token` values protect concurrent requests. On an uncertain write, the service reads back the customer or subscription. A 409 with no confirmed enrollment calls for checking the account before retrying. Maxio retains used tokens for at least an hour, including on validation failures.
- Invalid input returns 400, missing authentication 401, unavailable plans 404, and rejected enrollment 422. Billing failures return sanitized 502, 503 or 504 responses.

Official Maxio references used for this implementation include [authentication](https://developers.maxio.com/http/getting-started/authentication), [site settings](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/sites/read-site), [family products](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/product-families/list-products-for-product-family), [customer lookup](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/read-customer-by-reference), [customer creation](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/create-customer), [subscription creation](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/create-subscription), [customer subscriptions](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/list-customer-subscriptions), and [duplicate prevention](https://developers.maxio.com/http/getting-started/about-the-api/duplicate-prevention).

