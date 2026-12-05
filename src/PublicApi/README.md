# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

`/api/studio/*` endpoints list classes and session times, book and cancel, and (for administrators) list trainers and book a shopper into a class. They call Mindbody through the Mindbody C# SDK.

Settings come from the `Mindbody:` configuration section: `ApiKey`, `SiteId`, `Username`, `Password` and the optional `BaseUrl` (used verbatim as the API base address when set). The host refuses to start when a credential is missing. Keep them out of the repository, for example with user-secrets:

```
dotnet user-secrets set "Mindbody:ApiKey" "<value>" --project src/PublicApi
dotnet user-secrets set "Mindbody:SiteId" "<value>" --project src/PublicApi
dotnet user-secrets set "Mindbody:Username" "<value>" --project src/PublicApi
dotnet user-secrets set "Mindbody:Password" "<value>" --project src/PublicApi
```

The integration tests in `tests/PublicApiIntegrationTests/StudioEndpoints` run against the Mindbody sandbox site and need the same settings.
