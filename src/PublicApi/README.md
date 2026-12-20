# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Subscription billing is additive to the one-time Catalog → Basket → Order flow. Maxio is the
billing system of record; eShopOnWeb stores only stable references in Maxio customer and
subscription records.

JWT-authenticated endpoints:

| Method | Route | Purpose |
| --- | --- | --- |
| `GET` | `/api/subscription-plans` | Active, card-less plans from the configured product family |
| `POST` | `/api/subscriptions` | Subscribe to a plan (`{ "planHandle": "..." }`) |
| `GET` | `/api/my-subscriptions` | The caller's subscriptions with plan, price, state and next billing date |

`POST /api/subscriptions` is idempotent: the Maxio customer is looked up by a reference derived
from the authenticated user's id, and the subscription by a reference derived from the user id
and plan handle. Maxio's `uniqueness_token` protects against concurrent duplicate submissions;
a repeated request returns the existing subscription with `alreadySubscribed: true`.

### Configuration

Values are bound from the `Maxio:` section. In development, load them into .NET user-secrets
(this project's `UserSecretsId` is already set) from the environment variables:

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
# Optional: dotnet user-secrets set "Maxio:BaseUrl" "$MAXIO_BASE_URL"
```

`Maxio:BaseUrl` overrides the derived `https://{subdomain}.chargify.com` address verbatim when
set. Never commit credential values to this repository. Plans and prices are discovered at
runtime from the configured product family, so no numeric Maxio ids or plan handles are pinned
in code.

