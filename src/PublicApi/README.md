# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions (Maxio Advanced Billing)

Configure the `Maxio:` section (`ApiKey`, `Subdomain`, `ProductFamilyHandle`, optional `BaseUrl`) via user-secrets
(`dotnet user-secrets set Maxio:ApiKey ...`) or environment variables (`Maxio__ApiKey`, ...). The host refuses to start without them.
Endpoints (JWT): `GET /api/subscription-plans`, `POST /api/subscriptions`, `GET /api/my-subscriptions`,
`POST /api/subscriptions/{id}/switch`, `POST /api/subscriptions/{id}/cancel`.
