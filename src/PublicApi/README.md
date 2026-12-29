# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions (Maxio Advanced Billing)

Endpoints: `GET /api/subscription-plans`, `POST /api/subscriptions` (`{"planHandle": "..."}`), `GET /api/my-subscriptions`,
`POST /api/subscriptions/{id}/switch` (`{"planHandle": "..."}`), `POST /api/subscriptions/{id}/cancel` (JWT required).

Configuration (section `Maxio`, never committed): `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, optional `Maxio:BaseUrl`
(used verbatim when set). Load with user-secrets, e.g. `dotnet user-secrets set "Maxio:ApiKey" "<key>"`, or environment variables
`Maxio__ApiKey` etc. The host refuses to start when a required key is missing.
The Maxio SDK is a local `ProjectReference` into the installed maxio plugin; re-point it on another machine.
