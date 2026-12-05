# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

Endpoints under `/api/studio/...` (classes, session times, class and appointment bookings, cancels; `admin/trainers` and
`admin/class-bookings` for administrators) call Mindbody through the SDK that ships with the **mindbody** plugin
(`PublicApi.csproj` references it where the plugin is installed on this machine).

Settings (section `Mindbody:`; the host refuses to start when one of the first four is missing or blank):
`Mindbody:ApiKey`, `Mindbody:SiteId`, `Mindbody:Username`, `Mindbody:Password`, and the optional `Mindbody:BaseUrl`
(used verbatim as the API's base address). Tuning lives in the `Studio:` section (see `StudioOptions`).
Never put the values in a file of this repository; for development load them into user-secrets, e.g.
`dotnet user-secrets set "Mindbody:ApiKey" "$MINDBODY_API_KEY"` (likewise `SiteId`, `Username`, `Password` from
`MINDBODY_SITE_ID`, `MINDBODY_USERNAME`, `MINDBODY_PASSWORD`).

The bookings ledger (`StudioClients`, `StudioBookings`) lives in `CatalogContext`; the `StudioBookings` migration creates it.
See `mindbody-public-api-plan.md` at the repository root for the contract sheet and the decisions behind the code.
