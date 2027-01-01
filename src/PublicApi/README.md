# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Endpoints (JWT): `GET api/subscription-plans`, `POST api/subscriptions` `{ "planHandle": "..." }`, `GET api/my-subscriptions`,
`POST api/subscriptions/{id}/switch` `{ "planHandle": "..." }`, `POST api/subscriptions/{id}/cancel`.

Configuration (`Maxio:` section; never commit values): `ApiKey`, `Subdomain`, `ProductFamilyHandle`, optional `BaseUrl`
(used verbatim when set), optional `Environment` (`Us`/`Eu`), `PaymentCollectionMethod` (default `remittance`),
`VerifyOnStart` (default true). Set them with `dotnet user-secrets set "Maxio:ApiKey" "<value>" --project src/PublicApi`,
or export `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, `MAXIO_DEFAULT_PRODUCT_FAMILY`, `MAXIO_ENVIRONMENT`.
The SDK is referenced from the maxio plugin's `sdk/dotnet` (a machine-local project reference in `PublicApi.csproj`).
