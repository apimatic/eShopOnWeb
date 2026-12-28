# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions (Maxio Advanced Billing)

JWT-authenticated routes backed by Maxio (system of record): `GET /api/subscription-plans`, `POST /api/subscriptions` (`{"planHandle":"..."}`), `GET /api/my-subscriptions`, `POST /api/subscriptions/{id}/switch` (`{"planHandle":"..."}`), `POST /api/subscriptions/{id}/cancel`.

Configuration (section `Maxio:`; the host refuses to start if one of the first three is blank): `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, optional `Maxio:BaseUrl` (used verbatim as the API base address). Load them into user-secrets from `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, `MAXIO_DEFAULT_PRODUCT_FAMILY`:

    cd src/PublicApi
    dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
    dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
    dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"

The Maxio SDK is a project reference into the maxio plugin's `sdk/dotnet` (local to this machine; re-point it with `dotnet remove/add reference` elsewhere).
Without SQL Server run with `UseOnlyInMemoryDatabase=true`. Get a token from `POST /api/authenticate` (`demouser@microsoft.com` / the repo's default password).
