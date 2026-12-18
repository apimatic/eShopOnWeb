# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio)

Billing endpoints live in `BillingEndpoints/` and call Maxio through the Maxio Advanced Billing C# SDK.

Settings come from the `Maxio:` configuration section: `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:Environment` (`US` or `EU`) and the optional `Maxio:BaseUrl`, which is used verbatim as the API base address when set. The app refuses to start when a required key is missing. Put them in user-secrets (`dotnet user-secrets set "Maxio:ApiKey" ...` in this folder) or in `Maxio__*` environment variables; never in a file in this repository.

`PublicApi.csproj` references the SDK project by a path into the local Maxio plugin install (`marketplace/plugins/maxio/sdk/dotnet`). That reference is machine-local: re-point it with `dotnet remove reference` / `dotnet add reference` where the plugin lives elsewhere.
