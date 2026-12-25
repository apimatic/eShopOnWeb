# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

The Maxio-backed subscription API is additive to catalog and checkout:

- `GET /api/subscription-plans` lists eligible plans from the configured product family.
- `POST /api/subscriptions` accepts `{ "planHandle": "eshop-pro" }` and requires a UUID `Idempotency-Key` header. Reuse the same key when retrying one enrollment.
- `GET /api/my-subscriptions` returns the authenticated shopper's Maxio subscriptions.

All three routes require a JWT from `POST /api/authenticate`.

Configure `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle` from `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, and `MAXIO_DEFAULT_PRODUCT_FAMILY` in .NET user-secrets or the deployment's secret store. `Maxio:BaseUrl` is optional. Set `MAXIO_ENVIRONMENT` to `US` or `EU`; the key and subdomain select the Maxio sandbox site. Keep credential values out of appsettings and source control.

The SDK source is supplied by the installed `maxio-advanced-billing` plugin. If its project is outside the default sibling `codex-home` location, build with `-p:MaxioAdvancedBillingSdkProject=<path-to-MaxioAdvancedBilling.csproj>`.

