# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

Endpoints under `/api/studio/` (classes, slots, class and appointment bookings, cancellation, and the administrator-only `admin/trainers` and `admin/class-bookings`) call Mindbody through the MINDBODY Public API .NET SDK.

Settings come from the `Mindbody:` section: `Mindbody:ApiKey`, `Mindbody:SiteId`, `Mindbody:Username`, `Mindbody:Password`, and the optional `Mindbody:BaseUrl` (used verbatim when set). The app refuses to start when a required one is missing or blank. Provide them with user-secrets (`dotnet user-secrets set "Mindbody:ApiKey" ...` in `src/PublicApi`, read in the `Development` environment) or any other configuration source; never commit values. Rotating a secret needs a restart.

The `MindbodyPublicApi` project is referenced from the installed mindbody plugin, so the solution builds only where that plugin is installed at that path. The studio tests in `tests/PublicApiIntegrationTests/StudioEndpoints` call the real Mindbody sandbox.
