# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

`/api/studio/*` talks to Mindbody through the C# SDK from the **mindbody** plugin (a local `ProjectReference` to the plugin's `sdk/dotnet` project, so the plugin must be installed at that path to build).

Settings come from the `Mindbody:` section: `ApiKey`, `SiteId`, `Username`, `Password` and the optional `BaseUrl` override. The host refuses to start if one of the first four is missing or blank. Load them with user-secrets, never into a file in the repository:

```
dotnet user-secrets set "Mindbody:ApiKey" "<value of $MINDBODY_API_KEY>" --project src/PublicApi
dotnet user-secrets set "Mindbody:SiteId" "<value of $MINDBODY_SITE_ID>" --project src/PublicApi
dotnet user-secrets set "Mindbody:Username" "<value of $MINDBODY_USERNAME>" --project src/PublicApi
dotnet user-secrets set "Mindbody:Password" "<value of $MINDBODY_PASSWORD>" --project src/PublicApi
```

The integration tests in `tests/PublicApiIntegrationTests/StudioEndpoints` call the Mindbody sandbox with those settings. Design notes are in `mindbody-public-api-plan.md`.
