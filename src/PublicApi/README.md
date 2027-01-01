# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions (Maxio Advanced Billing)

Recurring billing lives beside the cart flow; Maxio is the system of record (nothing is stored locally).
Endpoints (JWT bearer, identity from the token): `GET /api/subscription-plans`, `POST /api/subscriptions`,
`GET /api/my-subscriptions`, `POST /api/subscriptions/{id}/switch`, `POST /api/subscriptions/{id}/cancel`.
Bodies for subscribe/switch: `{ "planHandle": "<handle from /api/subscription-plans>" }`.

Configuration (section `Maxio:`; never commit values — use user-secrets or environment variables):
`Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, optional `Maxio:BaseUrl` (used verbatim when set).
The host refuses to start when a required key is missing.

    dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi

The project references the Maxio SDK source that ships with the `maxio` plugin (a machine-local path; re-point it
with `dotnet remove reference` / `dotnet add reference` when the plugin lives elsewhere).
