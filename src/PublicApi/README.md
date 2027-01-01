# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions (Maxio Advanced Billing)

Recurring subscriptions are exposed on this API, with Maxio as the system of record:
`GET /api/subscription-plans`, `POST /api/subscriptions` (`{"planHandle": "..."}`), `GET /api/my-subscriptions`,
`POST /api/subscriptions/{id}/switch` (`{"planHandle": "..."}`), `POST /api/subscriptions/{id}/cancel`. All need a JWT.

Configuration (section `Maxio:`): `ApiKey` (secret), `Subdomain`, `ProductFamilyHandle`, optional `BaseUrl`
(used verbatim as the API base address when set). The host refuses to start when a required key is missing.
Load them into user-secrets, e.g. `dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi`.

The Maxio SDK is referenced as a local `ProjectReference` into the installed `maxio` plugin; re-point it on another machine.
