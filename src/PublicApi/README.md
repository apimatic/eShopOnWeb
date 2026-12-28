# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Maxio subscriptions

Recurring billing runs through Maxio Advanced Billing (system of record; nothing is stored locally).
Endpoints (JWT): `GET /api/subscription-plans`, `POST /api/subscriptions` (`{"planHandle":"..."}`, default `eshop-pro`),
`GET /api/my-subscriptions`, `POST /api/subscriptions/{id}/switch` (`{"planHandle":"..."}`), `POST /api/subscriptions/{id}/cancel`.

Configuration (`Maxio:` section; the host refuses to start if a required key is missing):
`Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, optional `Maxio:BaseUrl` (used verbatim).
Set them with user-secrets, e.g. `dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi`.

The Maxio SDK is referenced from the Maxio plugin's local install path (machine-specific `ProjectReference`);
building needs the .NET 10 SDK (`global.json` rolls forward). Run with `DOTNET_ROLL_FORWARD=Major`.
