# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Maxio subscription billing

Recurring subscriptions are billed through Maxio Advanced Billing (system of record). Endpoints (JWT required):
`GET /api/subscription-plans`, `POST /api/subscriptions`, `GET /api/my-subscriptions`,
`POST /api/subscriptions/{id}/switch`, `POST /api/subscriptions/{id}/cancel`.

Configuration (section `Maxio`, no defaults, the host refuses to start if a required key is missing):
`Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, and optional `Maxio:BaseUrl` (used verbatim when set).
Load them with `dotnet user-secrets set "Maxio:ApiKey" ...` (never commit values).
The project references the Maxio SDK by a local path (`PublicApi.csproj`); re-point it if your plugin install lives elsewhere.
