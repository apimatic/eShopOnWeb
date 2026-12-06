# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio)

The `/api/plans`, `/api/subscriptions/...` and `/api/admin/...` billing endpoints call Maxio Advanced Billing through the C# SDK.
Settings come from the `Maxio:` section: `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:Environment` (`us` or `eu`) and the optional `Maxio:BaseUrl` (used verbatim when set).
The host refuses to start when one is missing. Set them with `dotnet user-secrets set Maxio:ApiKey <value> --project src/PublicApi` (never in a file in the repo), or with `Maxio__ApiKey` style environment variables.
The SDK is referenced from the Maxio plugin's source by a local `ProjectReference`, so the build needs that plugin installed at the referenced path.
