# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Maxio subscriptions

Subscription billing (Maxio Advanced Billing is the system of record) is exposed on:
`GET /api/subscription-plans`, `POST /api/subscriptions`, `GET /api/my-subscriptions`,
`POST /api/subscriptions/{id}/switch`, `POST /api/subscriptions/{id}/cancel` (all JWT).

Configuration (`Maxio:` section; the host refuses to start when a required key is blank):
`Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, optional `Maxio:BaseUrl` (used verbatim), optional `Maxio:CallBudgetSeconds` (default 30).
Keep the key out of the repo: `dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi`.
The SDK is referenced from the Maxio plugin checkout by relative path (see `PublicApi.csproj`); re-point it if the plugin lives elsewhere.
