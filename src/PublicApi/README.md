# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscriptions

The JWT-protected subscription API is additive to the catalog, basket, and checkout routes:

- `GET /api/subscription-plans` lists active, no-card products from the configured Maxio product family. The highest-priced available plan is marked `isDefault` for the initial selection.
- `POST /api/subscriptions` accepts `{ "productHandle": "eshop-pro" }` and returns the Maxio subscription details.
- `GET /api/my-subscriptions` reads the signed-in shopper's subscriptions back from Maxio.

Configure the `Maxio` section with `ApiKey`, `Subdomain`, `ProductFamilyHandle`, and the optional HTTPS `BaseUrl`. The supplied `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, and `MAXIO_DEFAULT_PRODUCT_FAMILY` environment variables are mapped to the first three keys; development site settings can also come from PublicApi user-secrets. In Development, the API checks that the configured site is in Maxio test mode.

The API selects `remittance` collection on Relationship Invoicing sites and `invoice` collection on statement based sites. That lets Maxio create subscriptions without attempting an automatic card charge. User/plan reservations and stable Maxio references make repeated signup requests idempotent. The identity database migration is `AddSubscriptionEnrollments`; the in-memory provider keeps those reservations only until the process exits.

