# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions (Maxio Advanced Billing)

JWT-authenticated endpoints: `GET /api/subscription-plans`, `POST /api/subscriptions` (`{"planHandle": "..."}`),
`GET /api/my-subscriptions`, `POST /api/subscriptions/{id}/switch` (`{"planHandle": "..."}`), `POST /api/subscriptions/{id}/cancel`.

Configuration (section `Maxio`; keep secrets in user-secrets): `Maxio:ApiKey`, `Maxio:Subdomain`,
`Maxio:ProductFamilyHandle`, optional `Maxio:BaseUrl` (used verbatim as the API base address) and `Maxio:DefaultPlanHandle`.
The host refuses to start when a required value is missing. The SDK is referenced from the Maxio plugin's local path (machine-specific).
