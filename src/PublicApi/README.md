# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Studio bookings (Mindbody)

`/api/studio/*` endpoints (classes, session times, bookings, cancellations, trainers, front-desk booking) call Mindbody through the C# SDK of the `mindbody` plugin. The SDK is referenced by a project path into the plugin install directory (`PublicApi.csproj`); re-point it with `dotnet remove reference` / `dotnet add reference` if the plugin lives elsewhere.

Settings (section `Mindbody:`; the host refuses to start if one is missing): `Mindbody:ApiKey`, `Mindbody:SiteId`, `Mindbody:Username`, `Mindbody:Password`, and the optional `Mindbody:BaseUrl` (used verbatim as the API base address). Keep the values in user-secrets or the environment, never in the repository:

```
dotnet user-secrets set "Mindbody:ApiKey" "<value>" --project src/PublicApi
```

Booking claims are stored in `CatalogContext` (migration `AddStudioBookings`), so use SQL Server rather than the in-memory database for real deployments.
