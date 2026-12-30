# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi uses Maxio Advanced Billing for plan discovery, enrollment and account reads. These endpoints require a fresh bearer token from `POST /api/authenticate`. The token's Identity user ID determines the customer. Basket and order data are independent.

| Request | Result |
| --- | --- |
| `GET /api/subscription-plans` | `plans` contains unarchived products with handles in the configured family that allow signup without a card. Each plan includes its name, handle, price in cents, currency, interval and interval unit. |
| `POST /api/subscriptions` with `{"productHandle":"<handle from plans>"}` | `201` for a new subscription or `200` for an existing enrollment. The `subscription` contains the ID, plan, state and next billing date. Missing or extra fields return `400`. Unavailable plans return `404`. |
| `GET /api/my-subscriptions` | `subscriptions` contains the caller's current Maxio records for this family. A shopper without a Maxio customer gets an empty list. |

### Local sandbox

The Development host reads PublicApi user-secrets. To provision a new checkout from the supplied environment, use PowerShell at the repository root. The pipeline passes the values through standard input.

```powershell
@{ Maxio = @{
    ApiKey = $env:MAXIO_API_KEY
    Subdomain = $env:MAXIO_SITE_SUBDOMAIN
    ProductFamilyHandle = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi

$env:UseOnlyInMemoryDatabase = "true"
$env:DOTNET_ROLL_FORWARD = "Major"
dotnet run --project src/PublicApi --launch-profile PublicApi
```

The `Maxio` section takes precedence over the three environment variables above. An optional `Maxio:BaseUrl` replaces the derived API root, including any gateway path prefix. Use a trusted HTTPS destination because it receives the API credentials. Verify that the target is a test site before sandbox enrollment.

In a second PowerShell terminal, sign in, select a returned plan and submit it twice. Keep the server running throughout the check. In-memory Identity creates new user IDs on restart. A persistent Identity database preserves the mapping.

```powershell
$api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
$login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json `
    -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$headers = @{ Authorization = "Bearer $($login.token)" }
$plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
$plans | Format-Table
$body = @{ productHandle = Read-Host "Plan handle" } | ConvertTo-Json
1..2 | ForEach-Object {
    Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers `
        -ContentType application/json -Body $body | ConvertTo-Json -Depth 5
}
Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
```

### Billing behavior

- Identity supplies the email. Its user model has no first or last name, so new customers use the display name `eShop Shopper`. Cardless signup uses invoice collection (`remittance` on Relationship Invoicing sites). An active subscription does not imply that an invoice has been paid.
- The customer reference uses the Identity ID. Each user and plan handle has a deterministic subscription reference. Maxio enforces uniqueness. If a competing create returns `422`, the API looks up the matching record before reporting success. A repeated POST returns the existing state, including cancellation. Reactivation and plan changes are separate operations outside this flow.
- Subscription prices come from `product_price_in_cents` on each subscription. `nextBillingDate` is Maxio's `next_assessment_at` with its offset and can be null when no assessment is scheduled. During signup the API briefly rechecks a pending renewal. After an interrupted request, read the account or retry the same handle.
- Run `dotnet test tests/PublicApiIntegrationTests` for isolated HTTP tests. The subscription tests replace the outbound handler and require no sandbox credentials.

### Maxio contract sources

The implementation follows Maxio's [official .NET SDK](https://github.com/maxio-com/ab-dotnet-sdk/tree/75cfa27) for [authentication](https://github.com/maxio-com/ab-dotnet-sdk/blob/75cfa27/README.md), [site settings](https://github.com/maxio-com/ab-dotnet-sdk/blob/75cfa27/doc/controllers/sites.md), [family handles and pagination](https://github.com/maxio-com/ab-dotnet-sdk/blob/75cfa27/doc/models/list-products-for-product-family-input.md), [customer lookup and subscription lists](https://github.com/maxio-com/ab-dotnet-sdk/blob/75cfa27/doc/controllers/customers.md), [subscription creation and reads](https://github.com/maxio-com/ab-dotnet-sdk/blob/75cfa27/doc/controllers/subscriptions.md) and [subscription fields](https://github.com/maxio-com/ab-dotnet-sdk/blob/75cfa27/doc/models/subscription.md). Sandbox checks confirmed a missing customer lookup returns `404` and a duplicate subscription reference returns `422`.

