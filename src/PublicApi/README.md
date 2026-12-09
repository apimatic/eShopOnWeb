# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

The `/api/studio/...` endpoints call Mindbody through the Mindbody C# SDK. Settings come from the `Mindbody:` configuration section
(`Mindbody:ApiKey`, `Mindbody:SiteId`, `Mindbody:Username`, `Mindbody:Password`, and the optional `Mindbody:BaseUrl`, which replaces the
public API address when set). The app refuses to start when one of the first four is missing. Keep them out of the repository, for example:

```
dotnet user-secrets set "Mindbody:ApiKey" "<value>" --project src/PublicApi
```

The integration tests in `tests/PublicApiIntegrationTests/StudioEndpoints` call the real Mindbody sandbox; they read the credentials from
the environment variables `MINDBODY_API_KEY`, `MINDBODY_SITE_ID`, `MINDBODY_USERNAME` and `MINDBODY_PASSWORD`.
