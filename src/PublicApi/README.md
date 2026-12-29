# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

JWT-authenticated endpoints: `GET /api/subscription-plans`, `POST /api/subscriptions` (`{"planHandle":"..."}`),
`GET /api/my-subscriptions`, `POST /api/subscriptions/{id}/switch` (`{"planHandle":"..."}`), `POST /api/subscriptions/{id}/cancel`.

Settings (section `Maxio:`): `ApiKey`, `Subdomain`, `ProductFamilyHandle`, optional `BaseUrl` (used verbatim). Load secrets with
`dotnet user-secrets set "Maxio:ApiKey" ...` (from `MAXIO_API_KEY`), `Maxio:Subdomain` (`MAXIO_SITE_SUBDOMAIN`),
`Maxio:ProductFamilyHandle` (`MAXIO_DEFAULT_PRODUCT_FAMILY`). The host refuses to start if one is missing.
The project references the Maxio SDK source shipped with the maxio plugin (a machine-local `ProjectReference`; re-point it on another machine).
