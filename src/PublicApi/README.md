# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions are an additive capability alongside the existing one-time Catalog → Basket → Order flow.
Maxio is the billing system of record; every Maxio request is built to `maxio-spec/maxio/openapi.yaml`
(server template `https://{site}.chargify.com`, HTTP Basic with the API key as username and `x` as password).

### Endpoints (JWT required)

| Method | Route | Purpose |
| ------ | ----- | ------- |
| GET | `/api/subscription-plans` | Active plans in the configured Maxio product family (handle-based lookup, so re-seeds don't break it). |
| POST | `/api/subscriptions` | Enroll the caller in a plan; body `{"planHandle":"eshop-pro"}` (use any handle returned by the plans endpoint). |
| GET | `/api/my-subscriptions` | The caller's subscriptions, with plan, price, state and next billing date. |

`POST /api/subscriptions` is idempotent: Maxio customer and subscription references are derived from the
authenticated user id and plan handle, a lookup precedes creation, and a reference conflict is resolved by
reading back the winning record. Because no card is captured, subscriptions use the spec's `remittance`
collection method; no card data or 3-DS flow is involved.

### Configuration

All values come from the `Maxio` configuration section and must be supplied at runtime (for example via
.NET user-secrets in Development). No site, credential or catalog value is stored in this repository:

```sh
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi/PublicApi.csproj
```

`Maxio:BaseUrl` is optional. When present it is used verbatim (e.g. an EU host or a proxy); otherwise the
base address is derived from `Maxio:Subdomain`. All four keys are listed in `MaxioSettings`.

The JWT issued by `/api/authenticate` carries both the user name and the user id; subscription identity is
derived from the token, never from request bodies.

