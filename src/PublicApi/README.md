# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions (Maxio Advanced Billing)

JWT-authenticated endpoints backed by Maxio (the system of record): `GET /api/subscription-plans`,
`POST /api/subscriptions` (`{"planHandle": "..."}`), `GET /api/my-subscriptions`,
`POST /api/subscriptions/{id}/switch` (`{"planHandle": "..."}`), `POST /api/subscriptions/{id}/cancel`.

Configuration (section `Maxio`, no defaults in the repo): `ApiKey`, `Subdomain`, `ProductFamilyHandle`,
optional `BaseUrl` (used verbatim when set) and optional `PaymentCollectionMethod` (default `remittance`).
Set secrets with `dotnet user-secrets set "Maxio:ApiKey" ...` (or `Maxio__ApiKey` env vars). The host
refuses to start if a required key is missing or blank.
