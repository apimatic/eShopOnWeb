# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio)

Billing endpoints live under `/api/plans`, `/api/subscriptions` and `/api/admin/...` and call Maxio through its C# SDK.
Settings come from the `Maxio:` configuration section: `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:Environment` (`US`/`EU`) and the optional
`Maxio:BaseUrl` override (used verbatim). Keep the values in user-secrets, never in the repository:

    dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi

The app refuses to start when `Maxio:ApiKey` or `Maxio:Subdomain` is missing. See `maxio-advanced-billing-plan.md` for the design.
