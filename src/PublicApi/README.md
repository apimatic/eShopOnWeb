# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions (Maxio Advanced Billing)

JWT-authenticated endpoints (get a token from `POST /api/authenticate`):

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans on offer (configured product family) |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | Subscribe the caller |
| `GET /api/my-subscriptions` | The caller's subscriptions |
| `POST /api/subscriptions/{id}/switch` `{ "planHandle": "..." }` | Move to another plan |
| `POST /api/subscriptions/{id}/cancel` | Cancel now |

Write endpoints accept an optional `Idempotency-Key` header: the same key is the same request (everyone gets the first success); a new key or none is new work.

Configuration (`Maxio:` section): `ApiKey`, `Subdomain`, `ProductFamilyHandle`, and optional `BaseUrl` (used verbatim as the API base address). The host refuses to start without them. Keep the API key out of the repo:

    dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi
    dotnet user-secrets set "Maxio:Subdomain" "<site>" --project src/PublicApi
    dotnet user-secrets set "Maxio:ProductFamilyHandle" "<family-handle>" --project src/PublicApi
