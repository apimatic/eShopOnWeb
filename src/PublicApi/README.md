# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

The `/api/studio/...` endpoints call Mindbody through its C# SDK. Settings come from the `Mindbody:` configuration
section (`ApiKey`, `SiteId`, `Username`, `Password`, and the optional `BaseUrl` override that replaces the API's base
address verbatim). The app refuses to start when one of the four required settings is missing or blank. Keep the values
out of the repo, for example:

```
dotnet user-secrets set "Mindbody:ApiKey" "<value>" --project src/PublicApi
```

The integration tests in `tests/PublicApiIntegrationTests/StudioEndpoints` run against the Mindbody sandbox and read the
credentials from the environment variables `MINDBODY_API_KEY`, `MINDBODY_SITE_ID`, `MINDBODY_USERNAME` and
`MINDBODY_PASSWORD`. The SDK is referenced from the mindbody plugin's source on this machine (see the project
reference in `PublicApi.csproj`).
