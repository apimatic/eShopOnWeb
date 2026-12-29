# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions (Maxio Advanced Billing)

JWT-protected endpoints: `GET /api/subscription-plans`, `POST /api/subscriptions` (`{"planHandle":"..."}`), `GET /api/my-subscriptions`,
`POST /api/subscriptions/{id}/switch` (`{"planHandle":"..."}`), `POST /api/subscriptions/{id}/cancel`.
Configuration (section `Maxio:`): `ApiKey`, `Subdomain`, `ProductFamilyHandle`, optional `BaseUrl` (used verbatim). Keep the key in user-secrets:
`dotnet user-secrets set "Maxio:ApiKey" <key> --project src/PublicApi`. The host refuses to start when a required key is missing.
