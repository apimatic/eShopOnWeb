# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Maxio subscription billing

Subscriptions are billed through Maxio Advanced Billing (sandbox for development). Endpoints (JWT, from `/api/authenticate`):

- `GET /api/subscription-plans`, `GET /api/my-subscriptions`
- `POST /api/subscriptions` `{ "planHandle": "..." }`
- `POST /api/subscriptions/{id}/switch` `{ "planHandle": "..." }`, `POST /api/subscriptions/{id}/cancel`

Configuration lives in the `Maxio:` section: `ApiKey`, `Subdomain`, `ProductFamilyHandle`, optional `BaseUrl` (used verbatim), optional `Environment` (`US`/`EU`) and `PaymentCollectionMethod` (default `remittance`).
Never commit values; use user-secrets (`dotnet user-secrets set "Maxio:ApiKey" ...` in `src/PublicApi`) or environment variables. `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, `MAXIO_DEFAULT_PRODUCT_FAMILY` and `MAXIO_ENVIRONMENT` are used as fallbacks when the `Maxio:` key is not set. The host refuses to start when a required key is blank.
Note: `PublicApi.csproj` references the Maxio SDK by a machine-local path into the plugin install directory; re-point it on another machine.
