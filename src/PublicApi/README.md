# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions (Maxio Advanced Billing)

JWT-authenticated endpoints: `GET /api/subscription-plans`, `POST /api/subscriptions` (`{"planHandle": "..."}`),
`GET /api/my-subscriptions`, `POST /api/subscriptions/{id}/switch` (`{"planHandle": "..."}`), `POST /api/subscriptions/{id}/cancel`.

Configuration (section `Maxio:`; the host refuses to start if a required key is missing):
`Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle` (required), `Maxio:BaseUrl` (optional, used verbatim as the API base address),
`Maxio:Environment` (optional, `US`/`EU`). Load secrets with `dotnet user-secrets set "Maxio:ApiKey" "<key>"` in `src/PublicApi`.
If the `Maxio:` keys are unset, `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, `MAXIO_DEFAULT_PRODUCT_FAMILY` and `MAXIO_ENVIRONMENT` are used.
The SDK is referenced from the Maxio plugin's source (a machine-local `ProjectReference`); building needs the .NET 10 SDK (`global.json` rolls forward).
