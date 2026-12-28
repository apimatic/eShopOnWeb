# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

Subscription billing is an additive Maxio Advanced Billing flow. Configure `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle` through user-secrets or the deployment configuration provider. `Maxio:BaseUrl` is optional and takes precedence over the subdomain-derived API address when set. Do not store credential values in this repository.

All billing routes require a PublicApi JWT. Obtain one from `POST /api/authenticate`, then use it as a bearer token:

- `GET /api/subscription-plans` lists recurring products from the configured family.
- `POST /api/subscriptions` accepts `{ "planHandle": "eshop-pro" }`; the handle must come from the plan list.
- `GET /api/my-subscriptions` returns the signed-in user's Maxio subscriptions.

`priceInCents` is the exact amount from Maxio (for example, `29900` is `$299.00`). Subscription creation uses the site's supported nonautomatic invoice collection mode so shoppers can enroll without card capture. A repeated request for the same authenticated user and plan returns the existing subscription. A `202` response means the provider write is being reconciled; check `GET /api/my-subscriptions` again.

For a local demo without SQL Server LocalDB, start PublicApi with `UseOnlyInMemoryDatabase=true`. Billing mappings then last for the current process only; use the normal durable application database outside that demo mode.

