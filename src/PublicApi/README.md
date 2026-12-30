# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

These endpoints require a PublicApi bearer token. Get a fresh token after upgrading so it includes the Identity user ID. The storefront cookie alone is insufficient.

| Request | Result |
| --- | --- |
| `GET /api/subscription-plans` | `plans` lists the configured family's unarchived, card-optional products with handles. Prices are in cents per interval in the site's primary currency. |
| `POST /api/subscriptions` | Supply only `{"productHandle":"..."}` from the plan list. A new enrollment returns 201 and `created: true`. A repeat returns 200 and the same subscription ID. |
| `GET /api/my-subscriptions` | `subscriptions` contains the caller's plan subscriptions, including their current Maxio state, subscribed price, currency and nullable next billing date. An unknown customer gets an empty list. |

### Verify in the sandbox

From the repository root, provision user-secrets once per site using PowerShell. A configured `Maxio:` value takes precedence over its flat environment variable. Optional `Maxio:BaseUrl` overrides the default server from [Maxio's OpenAPI contract](../../maxio-spec/maxio/openapi.yaml), including any path prefix. Use a trusted HTTPS endpoint because it receives the API key.

```powershell
@{
    'Maxio:ApiKey' = $env:MAXIO_API_KEY
    'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
    'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
```

1. Start PublicApi in one terminal.

```powershell
$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

2. In another terminal, sign in and list the plans.

```powershell
$api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
$login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$headers = @{ Authorization = "Bearer $($login.token)" }
$plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
$plans | Format-Table
```

3. Subscribe twice to a listed handle. This creates a real sandbox subscription and invoice. Both responses should show the same ID. Check the state, price and next billing date in the account response.

```powershell
$body = @{ productHandle = 'eshop-pro' } | ConvertTo-Json
1..2 | ForEach-Object {
    Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType 'application/json' -Body $body | ConvertTo-Json -Depth 5
}
Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
```

4. Stop the host with Ctrl+C. To exercise the flow without contacting Maxio, run `dotnet test tests/PublicApiIntegrationTests`.

### Billing behavior

- The customer reference is derived from the immutable Identity ID. The account supplies the email. Identity has no name fields, so Maxio's required first and last names default to “eShop” and “Shopper”. In-memory Identity generates new user IDs on restart. Maxio retains the previous subscriptions. Use persistent Identity storage to preserve account continuity.
- This flow uses Maxio Relationship Invoicing with `remittance` collection. An active subscription can have an outstanding invoice. No card is collected or charged. The recurring price is `product_price_in_cents` when supplied, and the next billing date comes from `next_assessment_at`.
- Enrollment is serialized per shopper within the host. It checks the customer's Maxio subscriptions before writing, sends a deterministic subscription reference and rechecks rejected writes. A canceled, expired or failed signup permits a new enrollment. There is no automatic retry of a write. After a timeout check the account before resubmitting.
- Invalid input returns 400, unknown or unavailable handles return 404, and billing validation failures return 422. Provider errors return 502, 503 or 504 without exposing the response body.

