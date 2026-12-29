# Maxio subscriptions (PublicApi)

Endpoints (JWT; obtain a token from `POST /api/authenticate`):
`GET /api/subscription-plans`, `POST /api/subscriptions` `{"planHandle":"eshop-pro"}`, `GET /api/my-subscriptions`,
`POST /api/subscriptions/{id}/switch` `{"planHandle":"basic-plan"}`, `POST /api/subscriptions/{id}/cancel`.

Configuration (section `Maxio:`): `ApiKey`, `Subdomain`, `ProductFamilyHandle`, optional `BaseUrl` (used verbatim). The host refuses to start if the first three are missing.
Load them into user-secrets (never into files), from the environment:

    cd src/PublicApi
    dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
    dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
    dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"

Run locally with `DOTNET_ROLL_FORWARD=Major` and `UseOnlyInMemoryDatabase=true` (no SQL Server). The SDK is a local ProjectReference
to the maxio plugin's `sdk/dotnet` (see `PublicApi.csproj`); re-point it on another machine. Design record: `maxio-advanced-billing-plan.md`.
