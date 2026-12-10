# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio)

Subscription endpoints (`/api/plans`, `/api/subscriptions/...`, `/api/admin/plans/...`,
`/api/admin/subscriptions/...`) call Maxio through the Maxio Advanced Billing C# SDK. Settings come from
the `Maxio:` configuration section: `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:Environment` (`US` or `EU`)
and the optional `Maxio:BaseUrl` (used verbatim as the API base address when set). The host refuses to
start when the first three are missing. Keep the values in .NET user-secrets, never in a file:

    dotnet user-secrets set "Maxio:ApiKey" "<value>" --project src/PublicApi
    dotnet user-secrets set "Maxio:Subdomain" "<value>" --project src/PublicApi
    dotnet user-secrets set "Maxio:Environment" "US" --project src/PublicApi

`PublicApi.csproj` references the SDK project inside the maxio plugin by a relative path; re-point it
(`dotnet remove reference` / `dotnet add reference`) where the plugin is installed elsewhere.
The tests in `tests/PublicApiIntegrationTests/BillingEndpoints` run against the Maxio sandbox.
