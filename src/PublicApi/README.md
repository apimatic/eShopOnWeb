# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

Endpoints under `/api/studio/` (classes, slots, class/appointment bookings, cancel, and the `admin/` ones for the Administrators role) call Mindbody through the plugin SDK.

Settings (`Mindbody:` section; the host refuses to start when one of the first four is missing or blank):

- `Mindbody:ApiKey`, `Mindbody:SiteId`, `Mindbody:Username`, `Mindbody:Password`
- `Mindbody:BaseUrl` (optional): used verbatim as the API base address instead of the public one
- optional tuning: `Mindbody:TotalBudgetSeconds` (25), `Mindbody:AttemptTimeoutSeconds` (8), `Mindbody:ClassLookupHorizonDays` (60)

Keep the values out of the repository: `dotnet user-secrets set "Mindbody:ApiKey" ...` (or `Mindbody__ApiKey` environment variables). The integration tests read the sandbox credentials from `MINDBODY_API_KEY`, `MINDBODY_SITE_ID`, `MINDBODY_USERNAME` and `MINDBODY_PASSWORD`.

The SDK is referenced as a project from the mindbody plugin checkout, so the build needs that checkout at the referenced path. New tables (`StudioClients`, `StudioClaims`) come with the `AddStudioBookings` migration.
