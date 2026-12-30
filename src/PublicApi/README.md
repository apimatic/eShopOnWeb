# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi uses the Maxio Advanced Billing OpenAPI contract in `maxio-spec/maxio`.
Subscriptions run independently of baskets and orders. All three routes require
a bearer token from `POST /api/authenticate`. Sign in again if your token predates
the Identity user ID claim.

### Run against a sandbox

From the repository root in PowerShell, load the supplied environment variables
into PublicApi's development secret store without printing the key.

```powershell
@{
    'Maxio:ApiKey' = $env:MAXIO_API_KEY
    'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
    'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi

$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

The three section keys take precedence over the flat environment variables.
`MAXIO_ENVIRONMENT` selects the regional host from the spec. An optional
`Maxio:BaseUrl` override replaces the derived base address, including any
path prefix. Only configure trusted destinations since they receive Basic auth.
Use a persistent Identity database outside development. In-memory users get
new IDs on restart, so repeat the steps below within one run.

### Verify enrollment

Open a second PowerShell window. Use the HTTPS URL printed by PublicApi if
your launch profile differs. At the password prompt enter the seeded demo
password defined in `AuthorizationConstants.DEFAULT_PASSWORD`.

```powershell
$api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
$login = @{ username = 'demouser@microsoft.com'; password = Read-Host 'Password' -MaskInput }
$auth = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body ($login | ConvertTo-Json)
$headers = @{ Authorization = "Bearer $($auth.token)" }
$plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
$plans | Format-Table handle, name, priceInCents, currency, interval, intervalUnit
$body = @{ productHandle = Read-Host 'Enter a handle from the list' } | ConvertTo-Json
1..2 | ForEach-Object {
    $response = Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body -StatusCodeVariable status
    $status
    $response.subscription
}
(Invoke-RestMethod "$api/my-subscriptions" -Headers $headers).subscriptions
```

The first signup returns 201. A replay returns 200 with the same subscription
ID. Verify the plan, recurring price in cents, currency, state and
`nextBillingDate` in both responses and the account list. The date is Maxio's
`next_assessment_at`, which can be null. A request without a bearer token
returns 401. The only accepted signup field is `productHandle`.

### Billing behavior

- Browse lists unarchived products with handles in the configured family that
  can be bought without a card, billing address or shipping address. The site
  supplies the currency. Signup checks the current family before creating a customer.
- Customer references use the Identity user ID. The email comes from Identity.
  The reference app has no name fields, so the required Maxio first and last
  names are `eShop` and `Shopper`.
- Signup uses invoice collection (`remittance` on relationship invoicing sites,
  `invoice` on legacy sites). It creates a recurring obligation without taking
  a card payment. The account reads the subscribed price and state from Maxio.
- The enrollment key is the customer and product handle. Replays return the
  existing state, including for an ended plan. They do not reactivate it.
  Concurrent signups for a shopper serialize within the API process. Requests
  use deterministic Maxio references and re-read after an ambiguous write.
- Run `dotnet test tests/PublicApiIntegrationTests` to exercise the API with a
  simulated billing HTTP handler. This test suite makes no live billing calls.

