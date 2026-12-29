# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions (Maxio Advanced Billing)

JWT-authenticated endpoints: `GET /api/subscription-plans`, `POST /api/subscriptions` (`{"planHandle": "..."}`),
`GET /api/my-subscriptions`, `POST /api/subscriptions/{id}/switch` (`{"planHandle": "..."}`), `POST /api/subscriptions/{id}/cancel`.

Settings (`Maxio:` section): `ApiKey`, `Subdomain`, `ProductFamilyHandle`, optional `BaseUrl` (used verbatim), optional
`PaymentCollectionMethod` (default `remittance`), optional `Environment` (`Us`/`Eu`). Load secrets with user-secrets, e.g.
`dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi`. The host refuses to start if they are missing.
The SDK is referenced from the maxio plugin install path (see `PublicApi.csproj`); re-point that reference on another machine.
