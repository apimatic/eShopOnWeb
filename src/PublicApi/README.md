# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

`SubscriptionEndpoints/` adds recurring-subscription billing with Maxio Advanced Billing as the
billing system of record, alongside (never replacing) the one-time cart/checkout flow. JWT-authenticated:

- `GET /api/subscription-plans` — plans offered by the configured Maxio product family
- `POST /api/subscriptions` — subscribe the caller (`{"planHandle": "..."}`); idempotent per user+plan
- `GET /api/my-subscriptions` — the caller's subscriptions

Configuration comes from the `Maxio:` section (user-secrets / environment / secret store — never
hard-coded): `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, and the optional
`Maxio:BaseUrl` override (used verbatim as the API base address instead of deriving one from the
subdomain). The host refuses to start when a required key is missing or blank. No card capture:
subscriptions are created with invoice payment collection. The design and its SDK contract sheet
live in `maxio-advanced-billing-plan.md` at the repository root.

