# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscriptions

PublicApi exposes a JWT-authenticated subscription capability:

- `GET /api/subscription-plans` lists unarchived plans in the configured product family that do not require a payment method.
- `POST /api/subscriptions` accepts `{ "planHandle": "..." }`; the authenticated eShop user is the subscriber.
- `GET /api/my-subscriptions` returns that user's subscriptions, including plan, price, state, and the current period end.

Set `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, `MAXIO_ENVIRONMENT` (`US` or `EU`, per the bundled OpenAPI server configuration), and `MAXIO_DEFAULT_PRODUCT_FAMILY` in the environment. Load the values used by .NET from user-secrets:

```powershell
$project = "src/PublicApi/PublicApi.csproj"
dotnet user-secrets set "Maxio:ApiKey" $env:MAXIO_API_KEY --project $project
dotnet user-secrets set "Maxio:Subdomain" $env:MAXIO_SITE_SUBDOMAIN --project $project
dotnet user-secrets set "Maxio:ProductFamilyHandle" $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project $project
```

`Maxio:BaseUrl` is optional. When configured, PublicApi uses it as the API base URL. Otherwise it derives the URL from the Maxio subdomain and environment using the OpenAPI server configuration. Maxio customer references are derived from the eShop identity user ID, and subscription references are stable per user and plan, so retries return an existing active subscription.

For local verification, run PublicApi with `UseOnlyInMemoryDatabase=true` and `DOTNET_ROLL_FORWARD=Major`, authenticate through `POST /api/authenticate`, then send its token as a bearer token to the three endpoints above. Use the seeded demo user's credentials from `AuthorizationConstants`. Run subscribe and its retry in the same process: the in-memory Identity database assigns a new user ID after restart, so it cannot associate that fresh user with the earlier Maxio reference.

