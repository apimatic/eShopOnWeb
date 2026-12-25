# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

# Maxio subscription billing

PublicApi exposes authenticated recurring billing routes:

- `GET /api/subscription-plans` lists active recurring products from the configured Maxio product family. Use its `handle` values with the subscribe route.
- `POST /api/subscriptions` accepts `{"planHandle":"<handle from the plan list>"}` and returns the resulting subscription details. It uses remittance collection so plans that do not require a payment method can be enrolled without card capture.
- `GET /api/my-subscriptions` returns the signed-in user's current Maxio subscriptions.

For local development, load the sandbox values into .NET user-secrets:

```powershell
dotnet user-secrets set "Maxio:ApiKey" $env:MAXIO_API_KEY --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:Subdomain" $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:ProductFamilyHandle" $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi/PublicApi.csproj
```

`Maxio:BaseUrl` is optional; when supplied it overrides the SDK's subdomain-based API URL and is used verbatim. Set `UseOnlyInMemoryDatabase=true` when SQL Server LocalDB is unavailable; that mode loses the local user/customer and subscription claims when the process stops.

The Maxio Advanced Billing SDK is referenced from the plugin's bundled source because that SDK is not published on NuGet. This project reference points at the plugin installation used on this machine; another checkout or CI worker needs the plugin installed and the `ProjectReference` updated to that installation's `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`.

Run PublicApi with `DOTNET_ROLL_FORWARD=Major` when using the .NET 10 SDK with this repository's .NET 8 target, and use the `PublicApi` launch profile for the assigned development ports.
