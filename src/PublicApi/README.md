# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions (Maxio Advanced Billing)

Endpoints (JWT bearer from `POST api/authenticate`): `GET api/subscription-plans`, `POST api/subscriptions` (`{"planHandle":"..."}`),
`GET api/my-subscriptions`, `POST api/subscriptions/{id}/switch` (`{"planHandle":"..."}`), `POST api/subscriptions/{id}/cancel`.

Configuration (section `Maxio`; the host refuses to start without the first three): `Maxio:ApiKey`, `Maxio:Subdomain`,
`Maxio:ProductFamilyHandle`, optional `Maxio:BaseUrl` (used verbatim as the API base address). `MAXIO_ENVIRONMENT` selects `US` (default) or `EU`.
Load them into user-secrets, never into the repository:

    dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi
    dotnet user-secrets set "Maxio:Subdomain" "<site>" --project src/PublicApi
    dotnet user-secrets set "Maxio:ProductFamilyHandle" "<family-handle>" --project src/PublicApi

The Maxio .NET SDK ships as source with the maxio plugin and targets net10.0; `PublicApi.csproj` resolves it through the
`MaxioSdkProject` property (override it to point at your copy of the plugin's `sdk/dotnet`).
