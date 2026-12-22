# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription endpoints (Maxio billing)

The `SubscriptionEndpoints` folder exposes recurring-subscription billing backed by
Maxio Advanced Billing (see `src/Maxio/README.md` for the integration design):

* `GET /api/subscription-plans` — lists the subscribable plans (Maxio products of the configured product family). JWT required.
* `POST /api/subscriptions` — subscribes the authenticated shopper to a plan by `productHandle`. Idempotent: re-subscribing returns the existing live subscription. JWT required.
* `GET /api/my-subscriptions` — lists the authenticated shopper's subscriptions, including state and next billing date. JWT required.

Maxio settings come from the `Maxio:` configuration section (`ApiKey`, `Subdomain`, `ProductFamilyHandle`, optional `BaseUrl` override) with `MAXIO_*` environment variable fallbacks — configure them via .NET user-secrets locally; never commit credential values.
