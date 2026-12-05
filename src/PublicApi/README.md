# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

`/api/studio/*` talks to Mindbody through the SDK shipped with the `mindbody` plugin (referenced as a local project reference, so the plugin must be installed at that path to build).

Settings live in the `Mindbody:` section: `ApiKey`, `SiteId`, `Username`, `Password` and the optional `BaseUrl` (used verbatim as the API base address when set). The host refuses to start when one of the first four is missing. Keep them in user-secrets, never in a file:

    dotnet user-secrets set "Mindbody:ApiKey" "<value>"      # likewise SiteId, Username, Password

Booking claims are stored in `CatalogContext` (`StudioClients`, `StudioBookings`; apply the `StudioBookings` migration).
