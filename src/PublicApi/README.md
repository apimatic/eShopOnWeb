# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

The JWT-protected subscription routes are:

- `GET /api/subscription-plans` — list active products in the configured Maxio product family.
- `POST /api/subscriptions` — enroll the authenticated eShop user in the requested product handle. The body is `{ "productHandle": "..." }`.
- `GET /api/my-subscriptions` — list the authenticated user's Maxio subscriptions.

Configure the PublicApi `Maxio` section with `ApiKey`, `Subdomain`, and `ProductFamilyHandle`. `BaseUrl` is optional; when omitted, the Billing API URL is derived from the subdomain. For local development, keep these values in .NET user-secrets. Signup is allowed only when the configured Maxio site reports `test: true`.

Subscription links are stored with the Identity database and use deterministic Maxio references to recover from retries. `UseOnlyInMemoryDatabase=true` keeps those links only for the current process, as it does with the rest of the app's in-memory data.

