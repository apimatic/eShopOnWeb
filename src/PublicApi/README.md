# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

JWT-authenticated endpoints: `GET /api/subscription-plans`, `POST /api/subscriptions`, `GET /api/my-subscriptions`,
`POST /api/subscriptions/{id}/switch`, `POST /api/subscriptions/{id}/cancel`.
Settings (section `Maxio:`): `ApiKey`, `Subdomain`, `ProductFamilyHandle`, optional `BaseUrl`. Set them with
`dotnet user-secrets` or `Maxio__*` environment variables; the host refuses to start if one is missing.
