# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

`/api/studio/...` endpoints (classes, session times, bookings, cancellations, trainers, front-desk booking) call
Mindbody through the MINDBODY Public API .NET SDK. Settings come from the `Mindbody:` configuration section:
`Mindbody:ApiKey`, `Mindbody:SiteId`, `Mindbody:Username`, `Mindbody:Password` and the optional
`Mindbody:BaseUrl` (used verbatim as the API's base address when set). The app does not start without the first four.

Load the sandbox credentials into user-secrets from the environment (never into a file in the repository):

```
dotnet user-secrets set "Mindbody:ApiKey"   "$MINDBODY_API_KEY"   --project src/PublicApi
dotnet user-secrets set "Mindbody:SiteId"   "$MINDBODY_SITE_ID"   --project src/PublicApi
dotnet user-secrets set "Mindbody:Username" "$MINDBODY_USERNAME"  --project src/PublicApi
dotnet user-secrets set "Mindbody:Password" "$MINDBODY_PASSWORD"  --project src/PublicApi
```

The project references the SDK from the Mindbody plugin's `sdk/dotnet` folder, so it builds where that plugin is
installed at the same relative path. The tests in `tests/PublicApiIntegrationTests/StudioEndpoints` call the real sandbox.
