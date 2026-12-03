# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

`/api/studio/*` endpoints call the Mindbody Public API through the plugin's C# SDK (a `ProjectReference` to the SDK source, local to the machine where the plugin is installed).

Settings (`Mindbody:` section; never commit values): `ApiKey`, `SiteId`, `Username`, `Password`, and the optional `BaseUrl` override (used verbatim, no trailing slash). The host refuses to start when a required one is missing. For local development:

```
dotnet user-secrets set "Mindbody:ApiKey" "<value>" --project src/PublicApi
```

(and likewise `SiteId`, `Username`, `Password`). The integration tests in `tests/PublicApiIntegrationTests/StudioEndpoints` call the Mindbody sandbox and also accept `MINDBODY_API_KEY`, `MINDBODY_SITE_ID`, `MINDBODY_USERNAME`, `MINDBODY_PASSWORD` from the environment.
