# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions (Maxio Advanced Billing)

JWT-authenticated endpoints backed by Maxio: `GET /api/subscription-plans`, `POST /api/subscriptions` (`{"planHandle": "..."}`),
`GET /api/my-subscriptions`, `POST /api/subscriptions/{id}/switch` (`{"planHandle": "..."}`), `POST /api/subscriptions/{id}/cancel`.

Configuration (section `Maxio:`; never put values in the repo): `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`,
optional `Maxio:BaseUrl` (used verbatim when set). Load them with `dotnet user-secrets set "Maxio:ApiKey" ... --project src/PublicApi`.
The host refuses to start when a required key is missing. The SDK is a machine-local project reference to the Maxio plugin's `sdk/dotnet`;
re-point it with `dotnet remove reference` / `dotnet add reference` on another machine.
