# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscription billing

Subscription endpoints are JWT-authenticated and use the caller identity from the bearer token.

| Method | Route | Description |
|--------|-------|-------------|
| `GET` | `/api/subscription-plans` | Lists active plans in the configured Maxio product family. |
| `POST` | `/api/subscriptions` | Subscribes the caller to a plan. Body: `{ "productHandle": "<plan-handle>" }` (or `planHandle`). Repeat requests for the same live plan return the existing subscription. |
| `GET` | `/api/my-subscriptions` | Lists the caller's subscriptions with plan, price, state, and next billing date. |

### Configuration

Bind the `Maxio` section in configuration or user-secrets (never commit credential values):

- `Maxio:ApiKey`
- `Maxio:Subdomain`
- `Maxio:ProductFamilyHandle`
- `Maxio:BaseUrl` (optional; when set it overrides the URL derived from the subdomain)

The app also maps `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, and `MAXIO_DEFAULT_PRODUCT_FAMILY` environment variables into these settings, and uses `MAXIO_ENVIRONMENT` (`US` or `EU`) when deriving the base URL.
