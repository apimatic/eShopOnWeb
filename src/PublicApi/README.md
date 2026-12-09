# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

`/api/studio/*` endpoints (classes, session times, bookings, cancellations, trainers, front-desk bookings) call Mindbody through the Mindbody C# SDK.
Configure the `Mindbody:` section — `ApiKey`, `SiteId`, `Username`, `Password` and, optionally, `BaseUrl` (used verbatim instead of the public address).
The host refuses to start without the first four. Keep the values out of the repository, for example with user-secrets:

```
dotnet user-secrets set "Mindbody:ApiKey" "<value>" --project src/PublicApi
```

The tests in `tests/PublicApiIntegrationTests/StudioEndpoints` call the Mindbody sandbox and need those settings.
