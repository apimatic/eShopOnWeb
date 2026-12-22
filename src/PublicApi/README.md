# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

The `SubscriptionEndpoints` folder adds recurring-subscription billing on top of the
one-time Catalog → Basket → Order commerce flow. **Maxio Advanced Billing** is the billing
system of record; the integration is additive and lives in
`src/Infrastructure/Services/Maxio`.

| Endpoint | Description |
|---|---|
| `GET /api/subscription-plans` | Lists the plans (Maxio products) in the configured product family. |
| `POST /api/subscriptions` | Subscribes the caller to a plan: `{"productHandle": "eshop-pro"}`. Ensures a Maxio customer exists for the user (idempotent) and returns the subscription; if a live subscription to the plan already exists it is returned instead of creating a duplicate. |
| `GET /api/my-subscriptions` | Lists the caller's subscriptions with plan, price, state and next billing date. |

All three endpoints require a JWT (obtain one from `POST /api/authenticate`) and identify
the caller from the token's name claim.

### Configuration

Bind settings from the `Maxio:` configuration section — values are never stored in source
control. In Development they come from .NET user-secrets for this project
(`UserSecretsId` in `PublicApi.csproj`); elsewhere use `Maxio__*` environment variables.

| Key | Env var source | Notes |
|---|---|---|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Advanced Billing API key (Basic Auth username). |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Site subdomain; base URL derived as `https://{subdomain}.chargify.com` (US) / `https://{subdomain}.ebilling.maxio.com` (EU). |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Product family whose products are the subscription plans. Handles are stable; numeric IDs are not. |
| `Maxio:BaseUrl` | — | Optional override used verbatim instead of the derived URL. |
| `Maxio:Environment` | `MAXIO_ENVIRONMENT` (fallback) | `US` (default) or `EU`; only used when `BaseUrl` is unset. |
| `Maxio:PaymentCollectionMethod` | — | Default `invoice` — works on both legacy Statements and Relationship Invoicing sites without requiring a card on file. |

Seed the Development secrets (values from your environment, e.g.):

```bash
dotnet user-secrets set --project src/PublicApi "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set --project src/PublicApi "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set --project src/PublicApi "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

### Verifying the flow

```bash
# 1. Run the API (Development environment loads user-secrets):
#    dotnet run --project src/PublicApi   (https://localhost:53903)

# 2. Get a bearer token:
TOKEN=$(curl -sk -X POST https://localhost:53903/api/authenticate \
  -H "Content-Type: application/json" \
  -d '{"username":"demouser@microsoft.com","password":"<seeded password>"}' | jq -r .token)

# 3. List plans:
curl -sk -H "Authorization: Bearer $TOKEN" https://localhost:53903/api/subscription-plans

# 4. Subscribe (idempotent — repeat safely):
curl -sk -X POST https://localhost:53903/api/subscriptions \
  -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
  -d '{"productHandle":"eshop-pro"}'

# 5. See it in the account:
curl -sk -H "Authorization: Bearer $TOKEN" https://localhost:53903/api/my-subscriptions
```

The same customer/subscription state can be confirmed in the Maxio sandbox UI under
Customers and Subscriptions.

