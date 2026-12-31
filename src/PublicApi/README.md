# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi talks to Maxio Advanced Billing independently of basket and order checkout.
All three routes require a bearer token from `POST /api/authenticate`. Sign in again
after upgrading so the token includes the Identity user ID.

| Request | Result |
| --- | --- |
| `GET /api/subscription-plans` | `plans` lists recurring products in the configured family that are unarchived and allow signup without a card. Each plan includes its handle, name, price in cents, currency, interval and interval unit. |
| `POST /api/subscriptions` | Send `{"productHandle":"<handle from plans>"}`. Returns `201` with `subscription` on creation or `200` with the existing subscription for that shopper and plan. |
| `GET /api/my-subscriptions` | `subscriptions` lists the shopper's subscriptions in this family, including their current Maxio state. A new shopper gets an empty array. |

Signups use **remittance**. Maxio generates invoices for manual payment. An active
subscription does not establish that an invoice has been paid. The confirmation uses
the subscribed price and reports `nextBillingAt` from Maxio's next assessment, falling
back to the current period end. It can be null if Maxio supplies neither date.

### Configuration

Use .NET user-secrets for development. From the repository root in PowerShell, import
the supplied environment variables without printing the values.

```powershell
@{
    'Maxio:ApiKey' = $env:MAXIO_API_KEY
    'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
    'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
```

Explicit `Maxio:` settings take precedence over these environment variables.
`Maxio:BaseUrl` (environment variable `Maxio__BaseUrl`) optionally replaces the
derived site address, preserving a path prefix. Only point it at a trusted server
because requests carry the API key. The site determines sandbox status. Check the
site before exercising billing. No numeric catalog IDs are needed.

For deployment, set `Jwt__SigningKey` to the same private, high-entropy signing key
of at least 32 bytes on both hosts. The reference application's fallback signing key
and seeded passwords are public and suitable only for local demos.

### Verify with the sandbox

1. From the repository root run the following in PowerShell. The PublicApi launch
   profile selects Development and the assigned HTTPS port.

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In a second PowerShell window, authenticate and browse plans.

   ```powershell
   $api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
   $login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body (
       @{username='demouser@microsoft.com'; password='Pass@word1'} | ConvertTo-Json)
   $headers = @{Authorization="Bearer $($login.token)"}
   $plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
   $plans | Format-Table
   ```

3. Choose a returned handle. The following uses the demo's Pro Plan. Both calls
   should return the same subscription ID. Inspect the account to check the count,
   plan, price, state and next billing date.

   ```powershell
   $plan = $plans | Where-Object Name -eq 'Pro Plan' | Select-Object -First 1
   $body = @{productHandle=$plan.handle} | ConvertTo-Json
   1..2 | ForEach-Object {
       (Invoke-RestMethod "$api/subscriptions" -Method Post -ContentType application/json -Headers $headers -Body $body).subscription
   }
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
   ```

4. Run `dotnet test tests/PublicApiIntegrationTests --filter FullyQualifiedName~SubscriptionTests`
   for isolated tests with a simulated Maxio HTTP handler. These tests do not use
   the sandbox or require credentials.

### Identity, retries and failures

The customer reference is derived from the immutable Identity user ID. Maxio requires
a first and last name, so the integration uses "eShop Shopper" and the account email.
The in-memory database creates new user IDs on every restart. Maxio retains the
previous customers and subscriptions. Use persistent Identity storage across runs
and replicas for durable account continuity.

The server validates the handle against the family before creating a customer. It
checks existing subscriptions on each enrollment, serializes concurrent requests for
the shopper locally, and sends deterministic Maxio uniqueness tokens across replicas.
Use the same Maxio site and API key across replicas. A repeat request returns the
existing state, including canceled or expired states. Reactivation is outside this flow.

Invalid requests return `400`, unavailable plans `404` and rejected signups `422`.
Maxio may consume a uniqueness token even on failure. A `409` means an earlier
request could not be confirmed. On a conflict, timeout or other ambiguous failure,
read the account and retry the same handle. The server checks Maxio before writing.
Provider failures return `502`, `503` or `504` without passing provider bodies to callers.

### Maxio contract references

- [Authentication](https://developers.maxio.com/http/getting-started/authentication) and [duplicate prevention](https://developers.maxio.com/http/getting-started/about-the-api/duplicate-prevention)
- [Family product listing](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/product-families.md#list-products-for-product-family) and [site currency](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/site.md)
- [Customer creation, reference lookup and customer subscriptions](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/customers.md)
- [Create subscription](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/subscriptions.md#create-subscription), [collection methods](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/create-subscription.md) and [subscription pricing and dates](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/subscription.md)

