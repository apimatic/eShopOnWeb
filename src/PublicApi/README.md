# API Endpoints

This project configures API endpoints as individual classes. Compare these with the traditional controller-based endpoints in `/Web/Controllers/Api`.

## Maxio subscriptions

The PublicApi exposes JWT-authenticated endpoints:

- `GET /api/subscription-plans` lists the active products in the configured Maxio product family.
- `POST /api/subscriptions` enrolls the caller. The JSON body is `{"planHandle":"eshop-pro"}`.
- `GET /api/my-subscriptions` returns the caller's subscriptions from Maxio.

Configure the exact `Maxio` keys below through user-secrets or the host's configuration provider:

- `Maxio:ApiKey` from `MAXIO_API_KEY`
- `Maxio:Subdomain` from `MAXIO_SITE_SUBDOMAIN`
- `Maxio:ProductFamilyHandle` from `MAXIO_DEFAULT_PRODUCT_FAMILY`
- `Maxio:BaseUrl` is optional. If set, PublicApi uses it as the API base address; otherwise it derives the US API address from `Maxio:Subdomain`.

Customer references use the authenticated eShopOnWeb Identity user ID. Maxio is the source of truth for customer lookup, subscription status, recurring price, and billing dates. Enrollments use remittance billing, which lets a customer subscribe without a stored payment method and generates invoices instead of automatically charging a card.

For a local run, set `UseOnlyInMemoryDatabase=true` and run the PublicApi in Development so it loads .NET user-secrets. With the in-memory database, Identity user IDs reset at restart; use a persistent Identity database in a deployed environment so a user's Maxio reference stays stable.
