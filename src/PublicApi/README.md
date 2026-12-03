# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Studio bookings (Mindbody)

`/api/studio/*` talks to Mindbody through the Mindbody C# SDK. Settings come from the `Mindbody:` section:
`Mindbody:ApiKey`, `Mindbody:SiteId`, `Mindbody:Username`, `Mindbody:Password` (all required, the host refuses to
start without them) and the optional `Mindbody:BaseUrl` (used verbatim as the API base address). Keep the values in
user-secrets or your secret store, never in the repository:

    dotnet user-secrets set "Mindbody:ApiKey" "<value>" --project src/PublicApi

The SDK is referenced as a local project from the `mindbody` plugin; re-point the `ProjectReference` in
`PublicApi.csproj` if the plugin is installed elsewhere. The `StudioClients` and `StudioBookings` tables are added by
the `StudioBookings` migration.
