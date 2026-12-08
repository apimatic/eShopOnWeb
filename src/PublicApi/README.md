# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio)

Billing endpoints live in `Billing/` and talk to Maxio through the Maxio Advanced Billing C# SDK
(a local `ProjectReference` into the installed `maxio` plugin; re-point it with `dotnet add reference` on another machine).

Settings come from the `Maxio:` configuration section: `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:Environment` (`US`/`EU`)
and the optional `Maxio:BaseUrl` (used verbatim as the API base address when set). The host refuses to start when one is missing.
Keep them in user-secrets, never in the repo:

    dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi
    dotnet user-secrets set "Maxio:Subdomain" "<site>" --project src/PublicApi
    dotnet user-secrets set "Maxio:Environment" "US" --project src/PublicApi

`tests/PublicApiIntegrationTests/BillingEndpoints` runs against the Maxio sandbox using those secrets.
