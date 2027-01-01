# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

The three subscription endpoints require a PublicApi JWT. They read the configured Maxio product family and the shopper's current subscriptions from Maxio. `POST /api/subscriptions` takes `{"productHandle":"..."}`. Prices are integer cents. `nextBillingDate` is Maxio's current period end. A subscription is created using remittance on relationship-invoicing sites, or invoice collection on statement sites; this creates a bill and does **not** collect a card payment. Products requiring a card are listed but cannot be enrolled through this card-free flow.

For a local sandbox on Windows PowerShell, from the repository root:

1. Set the `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, `MAXIO_DEFAULT_PRODUCT_FAMILY`, and `MAXIO_ENVIRONMENT` environment variables for your sandbox. Put the first three in the PublicApi user-secret store (values stay outside this repository):

   ```powershell
   dotnet user-secrets set Maxio:ApiKey "$env:MAXIO_API_KEY" --project src/PublicApi
   dotnet user-secrets set Maxio:Subdomain "$env:MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
   dotnet user-secrets set Maxio:ProductFamilyHandle "$env:MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
   ```

   `Maxio:BaseUrl` is optional; when configured it is the API base address instead of the derived site address. Check that the target is a test site before creating subscriptions. For other deployments supply these same configuration keys through a secret provider. `MAXIO_ENVIRONMENT` identifies the supplied environment; it is not an API endpoint setting.

2. Run the API in the assigned port block. The in-memory store is for local use only and is reset on restart. The dev certificate must be trusted (`dotnet dev-certs https --check --trust`).

   ```powershell
   $env:DOTNET_ROLL_FORWARD = 'Major'
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. In another PowerShell window, authenticate and call the API. These are the seeded development credentials, not a production account. Substitute any eligible handle from the plan response.

   ```powershell
   $api = 'https://localhost:21903/api'
   $auth = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($auth.token)" }
   Invoke-RestMethod "$api/subscription-plans" -Headers $headers
   Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body '{"productHandle":"eshop-pro"}'
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers
   ```

   Repeat the POST and confirm the ID stays the same. A simultaneous request may receive 409 while the first is being reconciled; retry the read or POST. A different authenticated shopper has a separate customer and subscription list.

For deployment, use a persistent identity database and apply the included identity migration. A reservation keyed to site, user and product is committed before submitting a subscription, and its Maxio reference is used to reconcile uncertain outcomes. An unresolved reservation intentionally blocks additional submissions even after Maxio's 60-minute duplicate-prevention window; support must investigate the reservation and Maxio before manually resolving it. The in-memory provider loses both the reservation and seeded user identities on restart. One subscription per user, site and product is allowed by this flow, including after cancellation.

The existing reference app's development JWT key and seeded passwords are public. Outside Development, configure a private random `Authentication:JwtKey` of at least 32 bytes for both the Web token issuer and PublicApi; use proper user provisioning and secure storage. Development defaults are unsuitable for deployment. The Maxio client limits calls and backs off after 429 within each process; deployments with multiple instances must also coordinate the site's aggregate concurrency and backoff.

Maxio references: [authentication](https://ahshaikh.mintlify.app/introduction/authentication), [duplicate prevention](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention), [create subscription](https://ahshaikh.mintlify.app/api-reference/subscriptions/create-subscription), and [customer subscriptions](https://ahshaikh.mintlify.app/api-reference/customers/list-customer-subscriptions).

