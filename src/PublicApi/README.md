# Public API

This project exposes eShopOnWeb's API endpoints as individual classes. The subscription endpoints add recurring Maxio billing alongside the existing catalog and order API.

## Subscription API

All three routes require a bearer JWT issued by `POST /api/authenticate`.

| Route | Behavior |
| --- | --- |
| `GET /api/subscription-plans` | Lists available products from the configured Maxio product family, with Maxio price and interval details. |
| `POST /api/subscriptions` | Creates or returns the signed-in user's enrollment for a plan. |
| `GET /api/my-subscriptions` | Reads the signed-in user's enrollments and refreshes their current state and next billing date from Maxio. |

The create request takes the plan handle returned by the plans route and the Maxio customer name fields:

```json
{
  "planHandle": "eshop-pro",
  "firstName": "Demo",
  "lastName": "Shopper"
}
```

A new enrollment returns `201`; a repeat returns the same Maxio subscription with `200`. A request still being processed on another API instance, or one awaiting reconciliation, returns `202`; poll `GET /api/my-subscriptions` for the result. Customer references use the authenticated eShop user ID, and a durable unique row per user and plan prevents duplicate subscriptions. Maxio's subscription reference lets the service recover an enrollment if the API response is interrupted.

The create flow does not collect a payment method. It selects `invoice` or `remittance` from the Maxio site's invoicing architecture so signup does not attempt an automatic card charge. Maxio remains the source of truth for subscription state, amount, and next assessment date.

## Maxio configuration

The service binds `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, and the optional `Maxio:BaseUrl`. Without the override, the API address is derived from the configured site subdomain. The project has a `UserSecretsId`; for local development, map sandbox environment variables into user-secrets:

```powershell
dotnet user-secrets set "Maxio:ApiKey" "$env:MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$env:MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$env:MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

Set `Maxio:BaseUrl` only when the configured site needs a different API base address. Do not place credential values in repository files.

## Local development

The launch profile uses the PublicApi ports in `Properties/launchSettings.json`. For the in-memory development database:

```powershell
$env:DOTNET_ROLL_FORWARD = 'Major'
$env:UseOnlyInMemoryDatabase = 'true'
dotnet run --project src/PublicApi/PublicApi.csproj
```

The in-memory provider discards Identity users and enrollment mappings when the process stops. SQL Server deployments apply the enrollment table migration through the existing Identity database migration path.
