# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

`/api/studio/*` endpoints (classes, session times, bookings, cancellations, trainers, front-desk bookings) call Mindbody
through the Mindbody C# SDK. Configure the `Mindbody:` section: `ApiKey`, `SiteId`, `Username`, `Password` (all required,
the host refuses to start without them) and the optional `BaseUrl`. Keep them in user-secrets, e.g.
`dotnet user-secrets set "Mindbody:ApiKey" "<value>" --project src/PublicApi`. The integration tests in
`tests/PublicApiIntegrationTests/StudioEndpoints` run against the Mindbody sandbox with the same secrets.
The SDK is referenced as a local project (`PublicApi.csproj`), so the Mindbody plugin must be installed at that path.
