# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing sandbox

PublicApi reads `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle` from .NET configuration. If those keys are absent, it reads `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, and `MAXIO_DEFAULT_PRODUCT_FAMILY` from the process environment. The optional `Maxio:BaseUrl` replaces the subdomain-derived API address and may include a path prefix.

1. From the repository root, import the sandbox environment into PublicApi user-secrets and start the API with the in-memory database. The `PublicApi` launch profile uses HTTPS port `22443`. If you have a different assigned port block, use `--no-launch-profile --urls` with an HTTPS port in that block and set `ASPNETCORE_ENVIRONMENT=Development`.

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi

   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. Open [PublicApi Swagger](https://localhost:22443/swagger). Send `POST /api/authenticate` with `username` set to `demouser@microsoft.com` and the [seeded demo password](../ApplicationCore/Constants/AuthorizationConstants.cs). Copy the `token` from the response and enter `Bearer <token>` in Swagger's **Authorize** dialog.
3. Call `GET /api/subscription-plans`. The seeded Pro and Basic plans return `29900` and `2900` cents respectively, with currency `USD` and a monthly interval.
4. Send `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}`. Expect `201` with the Maxio subscription ID, plan, recurring price in cents, state, and `nextBillingDate`. Repeat the request and expect `200` with the same ID. A concurrent request can return `409` while the original enrollment is being confirmed. Retry the same request to retrieve it.
5. Call `GET /api/my-subscriptions` to read the shopper's current subscriptions from Maxio. Authenticate as the seeded `admin@microsoft.com` user and repeat the GET to verify account isolation.

Each Identity user can enroll once per plan handle through this API. A repeated request returns the existing subscription, including its current state after cancellation or expiration. An in-memory restart creates new seeded Identity user IDs, so the restarted demo accounts have new Maxio customer references. With a persistent Identity database, the IDs and references survive a restart.

The API enrolls plans that need neither a payment profile nor a shipping address at signup. Maxio issues recurring invoices using the site's supported invoicing method. The Maxio customer uses the account email and a display name derived from the login because the demo Identity model has no first- or last-name fields. `nextBillingDate` is the next payment assessment reported by Maxio, including retries when scheduled.

Configure a private signing key through `Jwt:SigningKey` (or `Jwt__SigningKey`) and provision real accounts before deploying the API. The bundled signing key and accounts are for the local demo.

[Maxio authentication](https://ahshaikh.mintlify.app/introduction/authentication) · [Duplicate prevention](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention) · [Customer subscriptions](https://ahshaikh.mintlify.app/api-reference/customers/list-customer-subscriptions)

