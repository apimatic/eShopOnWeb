# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

`/api/studio/*` talks to Mindbody through the SDK shipped with the `mindbody` plugin (a local `ProjectReference`, so building needs that plugin installed at the referenced path).
Settings are read from the `Mindbody:` section — `ApiKey`, `SiteId`, `Username`, `Password` and the optional `BaseUrl` (used verbatim when set) — and the host refuses to start when one is missing.
Locally, load them into user-secrets (`dotnet user-secrets set "Mindbody:ApiKey" ...`); elsewhere use `Mindbody__ApiKey` etc. The integration tests call the Mindbody sandbox and take the same values from the `MINDBODY_API_KEY`, `MINDBODY_SITE_ID`, `MINDBODY_USERNAME` and `MINDBODY_PASSWORD` environment variables.
Apply the `StudioBookings` EF migration before deploying to SQL Server.
