# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions (Maxio Advanced Billing)

Recurring subscriptions live in Maxio (system of record); no local storage. Endpoints (JWT, identity = token user name):
`GET /api/subscription-plans`, `POST /api/subscriptions` `{"planHandle":"..."}`, `GET /api/my-subscriptions`,
`POST /api/subscriptions/{id}/switch` `{"planHandle":"..."}`, `POST /api/subscriptions/{id}/cancel`.

Configuration (`Maxio:` section; use user-secrets or `Maxio__*` environment variables, never commit values):
`Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, optional `Maxio:BaseUrl` (used verbatim as API base),
optional `Maxio:PaymentCollectionMethod` (default `remittance`). The host refuses to start when they are missing.
The project references the Maxio .NET SDK by a machine-local path (`PublicApi.csproj`).
