# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscriptions

PublicApi provides a separate JWT-authenticated subscription flow. It does not change the existing basket and order checkout.

- `GET /api/subscription-plans` lists the non-archived products in the configured Maxio product family.
- `POST /api/subscriptions` accepts `{ "planHandle": "eshop-pro" }`, creates or reuses the caller's Maxio customer, and enrolls them in the selected plan. The handle must be present in the current configured family.
- `GET /api/my-subscriptions` reads the caller's subscriptions from Maxio.

All three routes require a bearer token. The caller is resolved from the JWT's name claim; request bodies cannot select another shopper.

Configure `MAXIO_ENVIRONMENT` as `us` or `eu`. Put the API key, site subdomain, and product-family handle into the PublicApi user-secrets store:

```powershell
dotnet user-secrets set "Maxio:ApiKey" "$env:MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$env:MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$env:MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

`Maxio:BaseUrl` is optional. When set, it replaces the SDK's configured site URL. No Maxio values belong in `appsettings*.json` or launch profiles.

For local runs without SQL Server LocalDB, set `UseOnlyInMemoryDatabase=true` and `DOTNET_ROLL_FORWARD=Major`, then start the `PublicApi` launch profile. The in-memory identity database loses subscription claims when the process stops. Apply the `AddMaxioSubscriptionClaims` EF migration when running against SQL Server.

Authenticate against PublicApi with `POST /api/authenticate` to obtain a bearer token. The seeded demo account is `demouser@microsoft.com` and uses the repository's `AuthorizationConstants.DEFAULT_PASSWORD`. Use that token for the subscription routes. A completed enrollment returns the Maxio plan, amount, currency, state, and next billing date; an uncertain provider write returns `202 Accepted` and can be reconciled by repeating the same request.

Enrollment requests Maxio to create an invoice rather than collect a card payment immediately. The subscription remains in Maxio as the source of truth, and any invoice is handled through the configured billing account.

The PublicApi project references the plugin-installed Maxio SDK source. Building this checkout on a different machine requires installing that plugin source and updating the project reference path in `PublicApi.csproj` and `PublicApiIntegrationTests.csproj`.

