# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio)

The billing endpoints (`/api/plans`, `/api/subscriptions/...`, `/api/admin/plans/...`, `/api/admin/subscriptions/...`) call Maxio through the Maxio Advanced Billing .NET SDK. Settings are read from the `Maxio:` configuration section: `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:Environment` (`US` or `EU`) and the optional `Maxio:BaseUrl` (used verbatim as the API base address when set). The host refuses to start when a required one is missing. Keep the values out of the repository, for example:

```
dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi
```

The project references the SDK source from the Maxio plugin install path, so building needs that plugin installed (and the .NET 10 SDK).
