# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscription billing (additive capability)

A JWT-authenticated, parallel subscription flow coexists with the normal Catalog → Basket → Order flow. Maxio Advanced Billing is the system of record; the contract in `maxio-spec/maxio` drives every Maxio call.

### Endpoints

| Method | Route | Description |
| --- | --- | --- |
| `GET` | `/api/subscription-plans` | Plans in the configured Maxio product family (handle, price, interval) |
| `POST` | `/api/subscriptions` | Body: `{ "planHandle": "..." }`. Ensures the Maxio customer exists, subscribes them, returns plan/price/state/next billing date |
| `GET` | `/api/my-subscriptions` | Subscriptions belonging to the JWT caller |

All three require `Authorization: Bearer <token>` from `POST /api/authenticate`. The caller identity always comes from the token; the request body cannot influence it.

### Configuration

Settings are bound from the `Maxio` section; no values are stored in this repository. In development, load them into .NET user-secrets from the environment:

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

| Key | Meaning |
| --- | --- |
| `Maxio:ApiKey` | API key (Basic auth username; password is `x` per spec) |
| `Maxio:Subdomain` | Site subdomain; used to build `https://{site}.chargify.com` (or the EU template when `MAXIO_ENVIRONMENT=EU`) |
| `Maxio:ProductFamilyHandle` | Handle of the product family that supplies the plans |
| `Maxio:BaseUrl` | Optional; when set, used verbatim instead of deriving the server URL |

Subscription creation uses Maxio's `remittance` collection method, which is spec-defined and does not require card capture. Maxio references are deterministic (`eshopweb:customer:<user>` and `eshopweb:subscription:<user>:<plan>`); combined with lookup-before-create and a per-key process lock, repeated/parallel subscribe requests return the same subscription instead of creating duplicates.
