# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio)

This project also exposes recurring-subscription billing powered by Maxio Advanced Billing
(see [Maxio/README.md](Maxio/README.md) for the integration design and configuration):

- `GET /api/subscription-plans` — list the available subscription plans
- `POST /api/subscriptions` — subscribe the authenticated user to a plan (idempotent)
- `GET /api/my-subscriptions` — list the authenticated user's subscriptions

All three endpoints require a JWT bearer token obtained from `POST /api/authenticate`.
Maxio credentials are supplied via .NET user-secrets (`Maxio:ApiKey`, `Maxio:Subdomain`,
`Maxio:ProductFamilyHandle`, optional `Maxio:BaseUrl`); no credential values are stored
in this repository.

