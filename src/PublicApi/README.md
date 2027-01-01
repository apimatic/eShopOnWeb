# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscriptions

PublicApi exposes these JWT-authenticated routes:

- `GET /api/subscription-plans` lists active products in the configured Maxio product family.
- `POST /api/subscriptions` accepts `{ "planHandle": "..." }` and returns the enrolled plan, price, state, and next billing time.
- `GET /api/my-subscriptions` returns subscriptions for the identity in the bearer token.

Configure the `Maxio` section with user-secrets or environment configuration. The supported keys are `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, and optional `Maxio:BaseUrl`. The first three map to `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, and `MAXIO_DEFAULT_PRODUCT_FAMILY`. If `Maxio:BaseUrl` is omitted, PublicApi uses `https://{Maxio:Subdomain}.chargify.com/`; an override is used as the API base address. The API key is sent using Maxio Billing API Basic Authentication over HTTPS.

Maxio customer references use the eShopOnWeb Identity user ID. Subscription creation checks the customer's Maxio subscriptions and sends a stable `uniqueness_token`, so retrying the same user's plan request returns the existing subscription instead of creating another one. Customer and subscription details remain in Maxio; PublicApi does not keep a second billing database.

The Maxio request patterns follow the Billing API documentation for [authentication](https://ahshaikh.mintlify.app/introduction/authentication), [product family plans](https://ahshaikh.mintlify.app/api-reference/product-families/list-products-for-product-family), [customer lookup](https://ahshaikh.mintlify.app/api-reference/customers/read-customer-by-reference), [customer subscriptions](https://ahshaikh.mintlify.app/api-reference/customers/list-customer-subscriptions), [subscription creation](https://ahshaikh.mintlify.app/api-reference/subscriptions/create-subscription), and [duplicate prevention](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention).

For signups without a payment profile, PublicApi selects Maxio's non-automatic collection method from the site architecture: `remittance` on Relationship Invoicing sites and `invoice` on statement-based sites. Automatic collection would require a payment method.

The method selection follows Maxio's [subscription payment method](https://ahshaikh.mintlify.app/core-concepts/subscription-signup#payment-methods) and [payment collection validation](https://ahshaikh.mintlify.app/help/announcements/2021-announcements#2021-11-05-payment-collection-validation-changes) documentation.
