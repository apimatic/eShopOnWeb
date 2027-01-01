# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi uses Maxio Advanced Billing for the catalog, customers and subscriptions. Basket and order checkout are independent. All three routes require a PublicApi bearer token. Sign in again after upgrading so your token contains the Identity user ID.

| Request | Result |
| --- | --- |
| `GET /api/subscription-plans` | `plans` contains the configured family's unarchived, handle-addressable plans that require neither a card nor an address. Each includes the price in cents, currency and billing interval. |
| `POST /api/subscriptions` | Send only `{"productHandle":"<handle from plans>"}`. Returns `201` for a new enrollment or `200` for an existing one. The body contains `created` and `subscription`. |
| `GET /api/my-subscriptions` | `subscriptions` contains the caller's current Maxio records for the configured family. An account without a billing customer gets an empty array. |

Each subscription includes its ID, plan, subscribed recurring price, state and nullable `nextBillingDate` (next assessment, falling back to the current period end). Billing uses remittance on relationship invoicing sites and invoice collection on legacy sites. Renewals generate invoices. No card is collected or charged by these endpoints.

### Configuration

Set these keys in PublicApi configuration. Development loads .NET user-secrets automatically. The named environment variables are fallbacks when a section key is absent. Standard .NET environment overrides such as `Maxio__BaseUrl` also work.

| Section key | Fallback |
| --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` |
| `Maxio:BaseUrl` | Optional absolute API base address. Supersedes subdomain derivation and preserves a path prefix. Use HTTPS. HTTP is allowed for loopback tests. |

Use a sandbox site with the seeded demo accounts. Only use this reference app's demo credentials and example JWT signing key locally. Use durable Identity storage, private signing keys and real accounts before deployment.

### Verify locally in PowerShell

From the repository root, with the sandbox environment variables available, load the secrets and run just PublicApi.

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

In a second PowerShell window at the repository root, sign in and browse the plans.

```powershell
$url = (Get-Content src/PublicApi/Properties/launchSettings.json -Raw | ConvertFrom-Json).profiles.PublicApi.applicationUrl.Split(';')[0]
$login = Invoke-RestMethod "$url/api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$headers = @{ Authorization = "Bearer $($login.token)" }
$plans = (Invoke-RestMethod "$url/api/subscription-plans" -Headers $headers).plans
$plans | Format-Table
```

Choose an exact handle from the list. This creates a recurring sandbox subscription. Repeat the POST to check that the ID stays the same.

```powershell
$body = @{productHandle = (Read-Host 'Product handle')} | ConvertTo-Json
Invoke-RestMethod "$url/api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body | ConvertTo-Json -Depth 5
Invoke-RestMethod "$url/api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
```

### Ownership and retries

* The Maxio customer reference is `eshop-` followed by the Identity user ID. The in-memory demo accounts have stable IDs. Deleting a local database does not delete Maxio records. Use separate sites for independent demo deployments.
* Maxio requires first and last names. The reference app stores only email, so newly created customers use the display name “eShop Shopper” and the account email.
* One enrollment per user and plan handle is returned regardless of state. A repeated POST does not reactivate a canceled subscription. Each read checks Maxio. Concurrent requests are serialized per shopper within an instance, and deterministic Maxio uniqueness tokens protect writes across instances for 60 minutes.
* Invalid input returns `400`, unavailable plans `404`, unconfirmed duplicate writes `409` and rejected enrollments `422`. Billing failures return `502`, `503` or `504`. After an ambiguous result, read the account before retrying the same handle. The API never blindly retries a write.

Run `dotnet test tests/PublicApiIntegrationTests` for the HTTP integration suite. Billing tests replace the outbound HTTP handler and need no Maxio account.

Maxio documentation covers [authentication](https://ahshaikh.mintlify.app/introduction/authentication), [family products](https://ahshaikh.mintlify.app/api-reference/product-families/list-products-for-product-family), [signup and collection methods](https://ahshaikh.mintlify.app/core-concepts/subscription-signup), [duplicate prevention](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention) and [customer subscriptions](https://ahshaikh.mintlify.app/api-reference/customers/list-customer-subscriptions).

