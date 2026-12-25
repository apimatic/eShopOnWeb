# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscriptions

These JWT-protected endpoints use Maxio Advanced Billing as the source of truth:

* `GET /api/subscription-plans` lists active products in `Maxio:ProductFamilyHandle` with their prices, intervals, currency, payment requirement and collection method.
* `POST /api/subscriptions` accepts `{ "productHandle": "..." }` and returns the subscription, its actual recurring price, state, next billing date, collection method and outstanding balance.
* `GET /api/my-subscriptions` lists the authenticated customer's current Maxio subscriptions. It does not accept a customer ID from the caller.

This integration enrolls without collecting payment details. It uses `remittance` for relationship-invoicing sites and `invoice` for legacy sites: Maxio issues an invoice, and the returned balance can be unpaid. Products requiring a card are listed but cannot be enrolled through this API. Taxes, components and other charges may affect the amount due; `priceInCents` is the recurring product price, not a payment confirmation. The product family and subscription details are read from Maxio, not hard-coded IDs.

### Configuration

Configure `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, and optionally `Maxio:BaseUrl` using configuration providers such as user secrets or a secret manager. Without an override the spec's US server template `https://{site}.chargify.com` is used. Set `Maxio:BaseUrl` to the complete base address for another region or a local test server. HTTPS is required except on loopback. The API key uses Maxio's HTTP Basic authentication with password `x`. `MAXIO_ENVIRONMENT` identifies the Maxio region; for non-US regions use the documented base URL override.

For this sandbox, the following PowerShell commands import the supplied environment variables into user secrets, outside the repository:

```powershell
dotnet user-secrets set --project src/PublicApi 'Maxio:ApiKey' $env:MAXIO_API_KEY
dotnet user-secrets set --project src/PublicApi 'Maxio:Subdomain' $env:MAXIO_SITE_SUBDOMAIN
dotnet user-secrets set --project src/PublicApi 'Maxio:ProductFamilyHandle' $env:MAXIO_DEFAULT_PRODUCT_FAMILY
```

Set `Jwt:SigningKey` to a private random value of at least 32 bytes in both hosts if they issue tokens for the same API. It is mandatory outside Development; Development falls back to the reference application's public example key if not configured, which is unsafe for real users. Existing tokens must be reissued after changing the key. The example seeded accounts and passwords are for local testing only.

### Local verification

Use a Maxio **test** site. This machine's PublicApi secrets are already configured. From the repository root, start a single API instance in the assigned port block:

```powershell
$env:DOTNET_ROLL_FORWARD = 'Major'
$env:UseOnlyInMemoryDatabase = 'true'
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$base = 'https://localhost:' + $env:APP_PORT_BLOCK_BASE
dotnet run --project src/PublicApi --no-launch-profile --urls $base
```

In another PowerShell terminal, authenticate and exercise the flow:

```powershell
$base = 'https://localhost:' + $env:APP_PORT_BLOCK_BASE
$login = Invoke-RestMethod -Method Post -Uri "$base/api/authenticate" -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$headers = @{ Authorization = 'Bearer ' + $login.token }
Invoke-RestMethod "$base/api/subscription-plans" -Headers $headers
$request = '{"productHandle":"eshop-pro"}'
Invoke-RestMethod -Method Post -Uri "$base/api/subscriptions" -Headers $headers -ContentType 'application/json' -Body $request
Invoke-RestMethod -Method Post -Uri "$base/api/subscriptions" -Headers $headers -ContentType 'application/json' -Body $request
Invoke-RestMethod "$base/api/my-subscriptions" -Headers $headers
```

The repeated POST returns the same subscription. Try `basic-plan` as a separate enrollment. Test-only invoices and customers are created on the sandbox. Stop the API before running the automated checks, and keep their host in the assigned port block:

```powershell
$env:DOTNET_ROLL_FORWARD = 'Major'
$env:ASPNETCORE_URLS = 'https://localhost:' + $env:APP_PORT_BLOCK_BASE
$env:ASPNETCORE_HTTPS_PORT = $env:APP_PORT_BLOCK_BASE
dotnet test tests/PublicApiIntegrationTests --filter FullyQualifiedName~SubscriptionSafetyTests
```

### Reliability and operations

The SQL-backed billing context uses the existing catalog connection and applies its own migration at startup. Its unique dispatch records coordinate API instances: one customer per identity and one enrollment per identity/product handle. Duplicate requests return the existing Maxio subscription, including after cancellation; creating another subscription to the same product requires an explicit future resubscription workflow. Do not share a billing database between different Maxio sites or independently managed identity stores. Back up the identity and billing databases together and preserve their records when deploying or restoring.

Maxio's create contract does not guarantee idempotent POSTs. Before a create, a durable record and reference are committed; a retry looks up that reference. If a request is interrupted, rejected, or its result is uncertain and lookup finds nothing, the API returns 409 instead of sending another create. Operators must investigate persistent pending records using the `CustomerAttempts` or `SubscriptionAttempts` reference and Maxio's lookup endpoints or support. Only after confirming the create cannot still complete and that no matching resource exists should an authorized operator clear the corresponding attempt and allow a new request. Never blindly clear these records. A found subscription is validated against the expected customer and product.

In-memory mode loses both identity IDs and dispatch records at restart and is only for local testing; it cannot provide cross-restart duplicate protection. Production needs durable SQL storage, backups, a private JWT signing key, and a deliberate reconciliation process. The existing application dependencies also produce NuGet vulnerability warnings that should be addressed before production deployment.

