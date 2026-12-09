# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

Endpoints under `/api/studio/` talk to Mindbody through the SDK that ships with the `mindbody` plugin
(`ProjectReference` in `PublicApi.csproj`, relative to the plugin's install directory).

Settings live in the `Mindbody:` section: `ApiKey`, `SiteId`, `Username`, `Password` (all required; the host refuses
to start when one is blank) and `BaseUrl` (optional; used verbatim as the API base address). Keep the credentials out of
the repository, for example with user-secrets:

```
dotnet user-secrets set "Mindbody:ApiKey" "<value of MINDBODY_API_KEY>" --project src/PublicApi
dotnet user-secrets set "Mindbody:SiteId" "<value of MINDBODY_SITE_ID>" --project src/PublicApi
dotnet user-secrets set "Mindbody:Username" "<value of MINDBODY_USERNAME>" --project src/PublicApi
dotnet user-secrets set "Mindbody:Password" "<value of MINDBODY_PASSWORD>" --project src/PublicApi
```

Tests marked `Sandbox_*` call the real Mindbody sandbox and are skipped (inconclusive) when no credentials are configured.
