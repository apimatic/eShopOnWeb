# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Maxio subscriptions

Recurring billing backed by Maxio Advanced Billing (additive to the catalog/basket/order flow).
Configuration section `Maxio` (the host refuses to start if it is incomplete):

| Key | Meaning |
| --- | --- |
| `Maxio:ApiKey` | Maxio API key (use `dotnet user-secrets`, never commit) |
| `Maxio:Subdomain` | Maxio site subdomain |
| `Maxio:ProductFamilyHandle` | Product family whose plans are offered |
| `Maxio:BaseUrl` | Optional; used verbatim as the API base address when set |

Endpoints (JWT bearer from `POST /api/authenticate`): `GET /api/subscription-plans`, `POST /api/subscriptions`
(`{"planHandle": "..."}`), `GET /api/my-subscriptions`, `POST /api/subscriptions/{id}/switch`
(`{"planHandle": "..."}`), `POST /api/subscriptions/{id}/cancel`.
