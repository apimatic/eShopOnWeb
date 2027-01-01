# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions (Maxio Advanced Billing)

JWT-protected endpoints under `/api/`: `GET subscription-plans`, `POST subscriptions` (`{"planHandle": "..."}`), `GET my-subscriptions`, `POST subscriptions/{id}/switch` (`{"planHandle": "..."}`), `POST subscriptions/{id}/cancel`.

Configuration (section `Maxio:`): `ApiKey` (secret), `Subdomain`, `ProductFamilyHandle`, optional `BaseUrl` (used verbatim when set). Set them with user-secrets, e.g. `dotnet user-secrets set "Maxio:ApiKey" "<value>" --project src/PublicApi`. The host refuses to start when a required key is missing. The SDK is referenced from the local `maxio` plugin checkout (machine-local path) and needs the .NET 10 SDK (`global.json` rolls forward).
