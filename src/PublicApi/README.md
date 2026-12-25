# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscriptions with Maxio Advanced Billing

The JWT-protected endpoints are `GET /api/subscription-plans`, `POST /api/subscriptions`, and `GET /api/my-subscriptions`. The POST body is `{ "productHandle": "eshop-pro" }`, using a handle returned by the plans endpoint. Prices are minor units (`priceInCents`); the subscription response includes its currency, state, current period end as `nextBillingDate`, and `paymentCollectionMethod`. The configured family supplies the plan list; no numeric catalog IDs are configured. The existing basket and checkout are separate.

The integration creates an invoice/remittance subscription (according to the site's invoicing architecture), so payment is **not** automatically collected from a card. Maxio remains authoritative for subscriptions and amounts. A Maxio customer is identified by the Identity user ID; because the reference app has no customer-name fields, new Maxio customers use `eShop Shopper` as their name and the account email. `/api/my-subscriptions` reads that customer's subscriptions directly from Maxio.

Configure `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle` through configuration or the environment variables `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, and `MAXIO_DEFAULT_PRODUCT_FAMILY`. `Maxio:BaseUrl` is an optional API base address override; otherwise `https://{subdomain}.chargify.com` is used. Use HTTPS for a real Maxio API key. Development user-secrets can be populated without recording the values in this repository:

```powershell
dotnet user-secrets set 'Maxio:ApiKey' $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set 'Maxio:Subdomain' $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set 'Maxio:ProductFamilyHandle' $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
```

For deployment outside Development, set `Authentication:JwtKey` (environment variable `Authentication__JwtKey`) to a private, unpredictable value of at least 32 UTF-8 bytes. Token creation and validation must use the same key; changing it invalidates existing tokens. Development alone falls back to the reference application's public demo key. The reference application also seeds publicly known demo accounts on startup: disable that seeding and remove or secure those accounts before exposing a deployment.

### Verify in the sandbox

The following PowerShell commands use the seeded reference-app user and a port in the assigned block. Start the API in one terminal:

```powershell
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project src/PublicApi --no-launch-profile --urls "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)"
```

In another PowerShell 7 terminal, obtain a bearer token, list plans, subscribe, and read the account. `-SkipCertificateCheck` is only for a local development certificate; omit it when the certificate is trusted.

```powershell
$base = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)"
$login = Invoke-RestMethod -SkipCertificateCheck -Method Post "$base/api/authenticate" -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$headers = @{ Authorization = "Bearer $($login.token)" }
Invoke-RestMethod -SkipCertificateCheck "$base/api/subscription-plans" -Headers $headers
Invoke-RestMethod -SkipCertificateCheck -Method Post "$base/api/subscriptions" -Headers $headers -ContentType 'application/json' -Body '{"productHandle":"eshop-pro"}'
Invoke-RestMethod -SkipCertificateCheck "$base/api/my-subscriptions" -Headers $headers
```

Repeating the POST returns the same subscription. Try `basic-plan` for the other seeded plan. The seeded plans may be accompanied by other products in the sandbox family. The API lists the current family contents, not a hard-coded catalog.

### Duplicate prevention and recovery

A unique Identity database record is committed before a subscription create is sent. It scopes a single enrollment to the Maxio base address, user, family, and product, including across application instances. Customer creation relies on Maxio's unique customer reference. An ambiguous create is never automatically re-sent: subsequent POSTs look up the saved subscription reference, returning `202` until found. A definitive validation error returns `422`; a billing outage or ambiguous response returns `502`. If a reference remains unresolved, an operator must inspect Maxio and the `SubscriptionAttempts` row (its `Id` is the Maxio subscription reference) and confirm the original request is no longer in flight and no subscription was created before removing the reservation. This also applies if a process stops after reserving but before sending. One reservation per plan is retained even if the subscription is later canceled; re-enrollment requires an explicit support workflow.

Use the shared SQL Identity database and apply its EF migration for durable, cross-instance protection. The sample in-memory database loses users and reservations on restart and cannot provide that guarantee across processes; restart creates a fresh demo Identity user and therefore a fresh Maxio customer. Never run multiple instances with separate in-memory Identity stores for billing.

