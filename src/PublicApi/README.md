# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (PublicApi)

The subscription API uses Maxio Advanced Billing as the source of billing state. It is separate from basket checkout. All three endpoints require a PublicApi bearer token:

- `GET /api/subscription-plans` lists non-archived products in the configured family, with their default recurring prices in cents and payment-method requirement.
- `POST /api/subscriptions` accepts `{ "productHandle": "eshop-pro" }` (use any eligible handle returned by the plan endpoint). It returns the Maxio subscription, including the recurring product price, currency, state, next scheduled billing date, collection method and outstanding balance.
- `GET /api/my-subscriptions` reads the authenticated user's subscriptions from Maxio.

Signups use **remittance** collection: Maxio invoices the customer and the returned balance may be due even when the subscription is active. This requires a Maxio site using Relationship Invoicing with remittance enabled and a product that does not require a payment method. This flow does not collect cards or settle invoices. The sandbox catalog values are examples, not application configuration.

The integration creates a unique Maxio customer reference from the Identity user ID. It permits one signup per user and plan for the lifetime of that reservation, including after cancellation; changing plans or re-enrollment requires a separate future workflow. A database reservation is committed before sending a signup, and a retry checks Maxio's subscription reference before it can respond. If the outcome of a signup is uncertain and no matching subscription is found yet, the API returns 409 rather than risk creating a duplicate. Operators should inspect the Maxio customer and subscription reference, confirm the original request has finished and reconcile the outcome before clearing a stuck reservation. All instances must share the same durable Identity database and Maxio settings. SQL Server deployments apply the included Identity migration at startup; protect and back up that database. The in-memory provider is for development only: restarting it recreates user IDs and loses reservations, so it cannot provide cross-restart idempotency.

### Configure and try it locally

In PowerShell, from the repository root, load the supplied sandbox credentials into the PublicApi user-secrets store (outside the repository):

```powershell
dotnet user-secrets set 'Maxio:ApiKey' $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set 'Maxio:Subdomain' $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set 'Maxio:ProductFamilyHandle' $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

The Maxio US base URL defaults to `https://{subdomain}.chargify.com`, per the supplied specification. `Maxio:BaseUrl` is an optional full API base URL override, useful for other Maxio regions and testing. Configure it through user-secrets or a secure configuration provider; do not put API keys in source control. The supplied `MAXIO_ENVIRONMENT` identifies the Maxio hosting region, not whether a site is a sandbox; use sandbox site credentials for testing.

In another PowerShell window, authenticate and exercise the endpoints:

```powershell
$api = 'https://localhost:54903/api'
$login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
$headers = @{ Authorization = "Bearer $($login.token)" }
Invoke-RestMethod "$api/subscription-plans" -Headers $headers
$signup = Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body '{"productHandle":"eshop-pro"}'
$signup
Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body '{"productHandle":"eshop-pro"}' # same subscription ID
Invoke-RestMethod "$api/my-subscriptions" -Headers $headers
```

The demo credentials and the repository's default JWT signing key are for development only. Outside Development, configure the same strong, unique `Jwt:SigningKey` (at least 32 UTF-8 bytes) in both Web and PublicApi using a secure configuration provider; PublicApi refuses to start with the demo key. The storefront cookie is not a PublicApi bearer token.
