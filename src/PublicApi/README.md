# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio)

Billing endpoints live under `/api/plans`, `/api/subscriptions` and `/api/admin/...`. Settings come from the
`Maxio:` configuration section: `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:Environment` (`US` or `EU`) and the
optional `Maxio:BaseUrl` override (used verbatim as the API base address). The host refuses to start when a
required one is missing. Locally, load them into user-secrets from the environment variables
`MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN` and `MAXIO_ENVIRONMENT`:

    dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
    dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
    dotnet user-secrets set "Maxio:Environment" "$MAXIO_ENVIRONMENT" --project src/PublicApi

The Maxio SDK is referenced from the maxio plugin on this machine (it needs the .NET 10 SDK to build).
