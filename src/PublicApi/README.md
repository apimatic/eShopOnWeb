# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions (Maxio Advanced Billing)

Endpoints (JWT): `GET /api/subscription-plans`, `POST /api/subscriptions` (`{"planHandle": "..."}`),
`GET /api/my-subscriptions`, `POST /api/subscriptions/{id}/switch` (`{"planHandle": "..."}`),
`POST /api/subscriptions/{id}/cancel`.

Configuration (section `Maxio:`): `ApiKey`, `Subdomain`, `ProductFamilyHandle` (all required, the host refuses to start without them),
optional `BaseUrl` (used verbatim as the API base), `DefaultPlanHandle`, `PaymentCollectionMethod` (default `remittance`).
Load them into user-secrets (never into files):

    dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi
    dotnet user-secrets set "Maxio:Subdomain" "<site>" --project src/PublicApi
    dotnet user-secrets set "Maxio:ProductFamilyHandle" "<family handle>" --project src/PublicApi

The env vars `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, `MAXIO_DEFAULT_PRODUCT_FAMILY` are also honoured when the keys are not otherwise set.
The SDK is referenced from the maxio plugin source; override its location with `-p:MaxioSdkProject=<path>`.
