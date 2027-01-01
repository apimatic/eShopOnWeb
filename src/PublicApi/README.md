# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscriptions

The authenticated PublicApi endpoints `GET /api/subscription-plans`, `POST /api/subscriptions` and `GET /api/my-subscriptions` use Maxio Advanced Billing. The POST body is `{ "productHandle": "eshop-pro" }`; choose a handle from the plan list. Prices are in cents. The response includes the Maxio state, price, billing interval, next scheduled billing date and payment collection method. Card-free subscriptions use remittance (or invoice on legacy sites): invoices must be paid separately; an active state does not mean an invoice was paid.

For local testing, load the sandbox variables into the PublicApi user-secrets store, then start the API in Development:

```powershell
dotnet user-secrets set --project src/PublicApi Maxio:ApiKey $env:MAXIO_API_KEY
dotnet user-secrets set --project src/PublicApi Maxio:Subdomain $env:MAXIO_SITE_SUBDOMAIN
dotnet user-secrets set --project src/PublicApi Maxio:ProductFamilyHandle $env:MAXIO_DEFAULT_PRODUCT_FAMILY
$env:DOTNET_ROLL_FORWARD = 'Major'
$env:UseOnlyInMemoryDatabase = 'true'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

In a second PowerShell window, authenticate and exercise the flow:

```powershell
$url = 'https://localhost:21743'
$login = Invoke-RestMethod "$url/api/authenticate" -Method Post -ContentType 'application/json' -Body (@{ username='demouser@microsoft.com'; password='Pass@word1' } | ConvertTo-Json)
$headers = @{ Authorization = 'Bearer ' + $login.token }
Invoke-RestMethod "$url/api/subscription-plans" -Headers $headers
$body = @{ productHandle='eshop-pro' } | ConvertTo-Json
Invoke-RestMethod "$url/api/subscriptions" -Method Post -ContentType 'application/json' -Headers $headers -Body $body
Invoke-RestMethod "$url/api/subscriptions" -Method Post -ContentType 'application/json' -Headers $headers -Body $body
Invoke-RestMethod "$url/api/my-subscriptions" -Headers $headers
```

Both POSTs should return the same subscription ID. The launch profile controls the port; use its HTTPS address if it differs. The in-memory database loses users and signup reservations on restart, so it cannot preserve their association with existing Maxio records. Use the persistent identity database and the included migration outside the demo.

The integration binds `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, and optional `Maxio:BaseUrl`. The override supplies the API base address; otherwise the site subdomain is used. Maxio credentials are server-side only. For non-Development hosts, configure a private, unpredictable `Authentication:JwtSigningKey` of at least 32 UTF-8 bytes in both Web and PublicApi when they issue tokens for the same API; demo accounts are seeded only in Development. Existing deployments should remove previously seeded demo accounts. Keep the identity database durable and shared across instances.

Each user can create one subscription per plan through this flow. A durable reservation and Maxio uniqueness token prevent repeated or concurrent submissions from creating another. A `202` response means the outcome is unresolved; retrying can reconcile it. If it remains unresolved after 50 minutes, the reservation is deliberately held for operator investigation rather than sending a potentially duplicate charge. The reservation contains the Maxio subscription reference (`eshop-` followed by its token). Inspect the Maxio subscription and signup outcome before any manual repair. The Maxio concurrency limit and 429 cooldown apply per application process; deployments with multiple processes or other Maxio clients must coordinate their combined concurrency.

Maxio API references: [authentication](https://ahshaikh.mintlify.app/introduction/authentication), [duplicate prevention](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention), [subscription creation](https://ahshaikh.mintlify.app/api-reference/subscriptions/create-subscription), and [payment methods](https://ahshaikh.mintlify.app/core-concepts/subscription-signup#payment-methods).

