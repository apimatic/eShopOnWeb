# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

`/api/studio/...` endpoints talk to Mindbody through the SDK shipped with the `mindbody` plugin (a `ProjectReference` to the plugin's `sdk/dotnet` source; re-point it with `dotnet remove/add reference` if the plugin is installed elsewhere).

Settings (section `Mindbody:`): `ApiKey`, `SiteId`, `Username`, `Password`, and optionally `BaseUrl` (used verbatim as the API base address). Keep the values out of the repository, e.g.

```
dotnet user-secrets set "Mindbody:ApiKey" "<value>" --project src/PublicApi
```

The app refuses to start when one of the four required values is missing. The integration tests in `tests/PublicApiIntegrationTests/StudioEndpoints` run against the Mindbody sandbox site and need the same settings.
