# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscriptions

PublicApi loads `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle` from configuration. `Maxio:BaseUrl` is optional; when omitted, the client uses the server template from `maxio-spec/maxio/openapi.yaml` (US by default, EU when `MAXIO_ENVIRONMENT` is `EU`). In Development, keep credentials in this project's .NET user-secrets.

All three routes require a PublicApi JWT. Obtain one from `POST /api/authenticate`, then pass it as `Authorization: Bearer <token>`:

- `GET /api/subscription-plans` lists unarchived Maxio products from the configured product family. Prices include `priceInCents`, `price`, and the Maxio site's currency.
- `POST /api/subscriptions` accepts `{"productHandle":"eshop-pro"}`. The handle must be one of the listed plans. The response is the Maxio subscription with its state, recurring price, and next billing and assessment dates. A duplicate request for the same account and plan returns the existing subscription.
- `GET /api/my-subscriptions` returns subscriptions for the authenticated account, read from Maxio.

Maxio customer references are derived from the authenticated eShopOnWeb user ID, so retries find the existing Maxio customer. Subscription enrollment links and in-flight reservations are stored in `CatalogContext`; they survive restarts with SQL Server. The in-memory provider keeps them only for the current process.

