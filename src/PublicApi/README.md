# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio)

Billing endpoints live under `/api/plans`, `/api/subscriptions/...` and `/api/admin/...` and call Maxio through the
Maxio Advanced Billing C# SDK. Settings come from the `Maxio:` configuration section (`ApiKey`, `Subdomain`,
`Environment` = `US` or `EU`, and the optional `BaseUrl` override, used verbatim). Keep them out of the repo, e.g.:

```
dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "<site subdomain>" --project src/PublicApi
dotnet user-secrets set "Maxio:Environment" "US" --project src/PublicApi
```

The host refuses to start when a required setting is missing. The `PublicApiIntegrationTests` billing tests call the
real Maxio sandbox. The project references the SDK shipped with the maxio plugin by a local path.
