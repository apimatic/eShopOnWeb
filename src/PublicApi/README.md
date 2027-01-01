# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi uses Maxio Advanced Billing for the catalog, customer links, and subscription state.
The basket, checkout, and orders remain independent. All three endpoints require a PublicApi
bearer token. Authenticate again if your token predates the addition of the Identity user ID claim.

| Request | Result |
| --- | --- |
| `GET /api/subscription-plans` | `plans` contains unarchived products with handles in the configured family that allow signup without a card. Prices are integer cents in the site's currency. |
| `POST /api/subscriptions` | Send only `productHandle`. Returns `201` for a new subscription or `200` with the same subscription for a repeat request. |
| `GET /api/my-subscriptions` | `subscriptions` contains the caller's Maxio subscriptions in this family, including their subscribed price, state, and next assessment time (`nextBillingAt`, nullable). A new user gets an empty array. |

### Configuration

Use a sandbox site for development. PublicApi reads these .NET configuration keys.

| Key | Environment fallback |
| --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` |
| `Maxio:BaseUrl` | Optional absolute API base address, including any path prefix. Overrides the subdomain. Use HTTPS except for local loopback tests. |

To initialize another development machine, run this PowerShell command from the repository root
with the sandbox environment variables populated. It passes values over stdin to the user-secrets store.

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

### Verify with PowerShell

1. Start PublicApi from the repository root. Keep this process running for the whole check.

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In another PowerShell session at the repository root, sign in and list plans.

   ```powershell
   $profileSettings = Get-Content src/PublicApi/Properties/launchSettings.json -Raw | ConvertFrom-Json
   $api = $profileSettings.profiles.PublicApi.applicationUrl.Split(';')[0]
   $login = @{username='demouser@microsoft.com'; password='Pass@word1'} | ConvertTo-Json
   $auth = Invoke-RestMethod "$api/api/authenticate" -Method Post -ContentType application/json -Body $login
   $headers = @{Authorization="Bearer $($auth.token)"}
   (Invoke-RestMethod "$api/api/subscription-plans" -Headers $headers).plans
   ```

3. Select a listed handle. This example creates a real recurring sandbox invoice subscription.
   Run both requests in the same session and compare their IDs with the account response.

   ```powershell
   $signup = @{
     Uri = "$api/api/subscriptions"
     Method = 'Post'
     Headers = $headers
     ContentType = 'application/json'
     Body = @{productHandle='eshop-pro'} | ConvertTo-Json
   }
   (Invoke-RestMethod @signup).subscription | ConvertTo-Json -Depth 4
   (Invoke-RestMethod @signup).subscription.id
   (Invoke-RestMethod "$api/api/my-subscriptions" -Headers $headers).subscriptions | ConvertTo-Json -Depth 4
   ```

4. Stop PublicApi with Ctrl+C. To run all tests without making Maxio calls, clear any inherited
   server URL in the test shell so the Web test host avoids an HTTPS redirect.

   ```powershell
   Remove-Item Env:ASPNETCORE_URLS -ErrorAction SilentlyContinue
   dotnet test eShopOnWeb.sln
   ```

### Billing behavior

- The customer reference is derived from the Identity user ID. Keep Identity persistent across
  deployments. In-memory demo users receive fresh IDs on restart, while sandbox invoices and
  subscriptions remain in Maxio. Production deployments also need private JWT signing keys and
  real user profiles in place of the sample credentials. When name claims are absent, the demo
  supplies `eShop Shopper` for Maxio's required names and uses the account email.
- The API uses invoice collection (`remittance` on Relationship Invoicing sites, `invoice` on
  legacy sites). An active subscription does not establish that an invoice has been paid.
- The API reuses a subscription per user and product unless it is canceled, expired, or failed to
  create. The same user may subscribe to different plans. Maxio's unique customer reference and
  operation-specific uniqueness tokens protect concurrent writes. Maxio rejects reused tokens
  for 60 minutes. The API confirms duplicates by reading Maxio, including after that window.
- A `400` indicates invalid input and a `404` an unavailable plan. For a `409`, timeout, or
  ambiguous provider failure, check the account before retrying the same handle. Honor
  `Retry-After` on a throttled `503`. A rejected signup returns `422`.

Maxio Billing API references

- [Family products](https://ahshaikh.mintlify.app/api-reference/product-families/list-products-for-product-family)
- [Customer references](https://ahshaikh.mintlify.app/api-reference/customers/create-customer)
- [Subscription creation and collection methods](https://ahshaikh.mintlify.app/api-reference/subscriptions/create-subscription)
- [Customer subscriptions](https://ahshaikh.mintlify.app/api-reference/customers/list-customer-subscriptions)
- [Duplicate prevention](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention)

