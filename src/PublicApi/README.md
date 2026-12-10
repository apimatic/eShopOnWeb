# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

`/api/studio/*` talks to Mindbody through the C# SDK from the mindbody plugin (referenced as a project reference to the plugin copy, so building needs the plugin installed at that path).

Settings, read from the `Mindbody:` section (the host refuses to start when `ApiKey`, `SiteId`, `Username` or `Password` is missing or blank):
`Mindbody:ApiKey`, `Mindbody:SiteId`, `Mindbody:Username`, `Mindbody:Password`, and the optional `Mindbody:BaseUrl` (used verbatim as the API base address when set).
Load them with `dotnet user-secrets set "Mindbody:ApiKey" ... --project src/PublicApi` (never into a file in this repository). The studio's staff token is issued from `Username`/`Password` and renewed automatically.

Routes: `GET /api/studio/classes`, `GET /api/studio/slots`, `POST /api/studio/class-bookings`, `POST /api/studio/appointment-bookings`, `DELETE /api/studio/class-bookings/{id}`, `DELETE /api/studio/appointment-bookings/{id}`, and for administrators `GET /api/studio/admin/trainers`, `POST /api/studio/admin/class-bookings`.
Tests in `tests/PublicApiIntegrationTests/StudioEndpoints` run against the Mindbody sandbox.
