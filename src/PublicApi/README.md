# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi reads plans and subscriptions directly from Maxio Advanced Billing. Basket and order checkout are independent. The client implements the operations and schemas in [the checked-in contract](../../maxio-spec/maxio/openapi.yaml).

### Configure the sandbox

From the repository root, import the environment variables into PublicApi's development user-secrets once per machine. The same variables are fallbacks when the corresponding section keys are absent.

```powershell
@{
    "Maxio:ApiKey" = $env:MAXIO_API_KEY
    "Maxio:Subdomain" = $env:MAXIO_SITE_SUBDOMAIN
    "Maxio:ProductFamilyHandle" = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
```

The default server is `https://{site}.chargify.com`. The optional `Maxio:BaseUrl` replaces it, including any path prefix. Use a trusted HTTPS address because the client sends the API key to that server. Confirm the configured site is a sandbox before creating test subscriptions.

### Verify in PowerShell

1. Start PublicApi from the repository root.

```powershell
$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

2. In another terminal, sign in with the seeded shopper. Use the demo password from `src/ApplicationCore/Constants/AuthorizationConstants.cs`. The Web storefront cookie cannot authorize these routes.

```powershell
$api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
$login = @{ username = 'demouser@microsoft.com'; password = (Read-Host 'Demo password') }
$auth = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType 'application/json' -Body ($login | ConvertTo-Json)
$headers = @{ Authorization = "Bearer $($auth.token)" }
$plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
$plans | Format-Table
```

3. Pick a handle from the list. Run the POST twice and compare the IDs with the account response.

```powershell
$body = @{ planHandle = (Read-Host 'Plan handle') } | ConvertTo-Json
1..2 | ForEach-Object {
    $r = Invoke-WebRequest "$api/subscriptions" -Headers $headers -Method Post -ContentType 'application/json' -Body $body
    $r.StatusCode
    ($r.Content | ConvertFrom-Json).subscription
}
(Invoke-RestMethod "$api/my-subscriptions" -Headers $headers).subscriptions
```

The first enrollment returns `201`. Repeating it returns `200` with the same subscription. Check the plan, recurring price in integer cents, currency, interval, state and next billing timestamp. Account data uses the subscribed price even if the current catalog price has changed. The next date uses Maxio's next assessment time, falling back to the current period end when available.

### Behavior and limits

- Only active products with a handle and no card requirement in the configured family are offered. Signup uses invoice collection (`remittance` on relationship invoicing sites, `invoice` on legacy sites). An active subscription does not imply a paid invoice.
- The JWT identifies an Identity user. Maxio's customer reference uses the user's ID, and the email comes from Identity. The sample has no first or last name fields, so required customer names default to “eShop Shopper”.
- The service serializes enrollment per shopper, checks existing subscriptions, and sends a deterministic Maxio reference for each enrollment. Different plans can coexist. A canceled, expired or failed enrollment permits a new signup. After an ambiguous write, the service reads Maxio again before reporting the outcome.
- A fresh in-memory run creates new Identity IDs. Earlier sandbox records remain in Maxio. Use persistent Identity storage to keep the association across restarts and replace the reference app's demo credentials and JWT signing key before a production deployment.
- Missing or invalid tokens return `401`. Invalid plan selections return `400`, provider validation failures return `422`, and upstream failures return `502`, `503` or `504`. Check the account before retrying an interrupted request.

Run `dotnet test tests/PublicApiIntegrationTests` for automated checks. The subscription tests replace the HTTP handler and make no sandbox calls.

