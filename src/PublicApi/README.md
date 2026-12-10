# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

`/api/studio/*` serves the studio's classes, one-to-one sessions and bookings through the Mindbody C# SDK.

Settings come from the `Mindbody:` section (`ApiKey`, `SiteId`, `Username`, `Password`, and the optional `BaseUrl`,
which when set replaces the API's public address verbatim). The host refuses to start when one of the four required
keys is missing. Keep the values out of the repository, e.g.:

```
dotnet user-secrets set "Mindbody:ApiKey" "<value>" --project src/PublicApi
```

Tests under `tests/PublicApiIntegrationTests/StudioEndpoints` call the Mindbody sandbox (no stubs) and need those
settings in user-secrets or the environment (`Mindbody__ApiKey`, ...).
