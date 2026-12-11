# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions (Maxio Advanced Billing)

Recurring billing runs alongside the one-time Catalog/Basket/Order flow. Maxio is the system of record; the app keeps only a user-to-subscription link (`MaxioSubscriptionLinks`, primary key = user, which doubles as the duplicate-prevention claim).

Endpoints (JWT bearer from `POST /api/authenticate`; the shopper is the token's name claim):

- `GET /api/subscription-plans` — plans of the configured product family (`truncated` is true if the catalog read was capped)
- `POST /api/subscriptions` body `{"planHandle":"..."}` — ensures a Maxio customer, creates the subscription; 201 on create, 200 when the shopper already has one, 409 while another request is in flight
- `GET /api/my-subscriptions` — plan, price, state, next billing date (`stale: true` if Maxio could not be read)

Configuration (section `Maxio`; secrets via user-secrets or environment, never in the repo): `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, optional `Maxio:BaseUrl` (used verbatim as the API base address when set). The host refuses to start if the first three are missing.

```
dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi
```
