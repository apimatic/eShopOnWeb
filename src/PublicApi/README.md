# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Maxio subscription billing

Additive recurring-subscription endpoints (JWT, caller taken from the token), Maxio Advanced Billing is the system of record:
`GET /api/subscription-plans`, `POST /api/subscriptions` `{ "planHandle": "..." }`, `GET /api/my-subscriptions`,
`POST /api/subscriptions/{id}/switch` `{ "planHandle": "..." }`, `POST /api/subscriptions/{id}/cancel`.

Configuration (section `Maxio:`; never commit values): `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`,
optional `Maxio:BaseUrl` (used verbatim instead of deriving from the subdomain). The host refuses to start when they are missing.
Dev: `dotnet user-secrets set "Maxio:ApiKey" ...` in `src/PublicApi`. The SDK is referenced from the maxio plugin's source
(`PublicApi.csproj` ProjectReference; re-point it on another machine).
