# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

The `/api/studio/...` endpoints call Mindbody through the SDK that ships with the mindbody plugin.
Settings (section `Mindbody:`): `ApiKey`, `SiteId`, `Username`, `Password`, and the optional `BaseUrl`
(used verbatim as the API base address when set). The host refuses to start when a required value is blank.
Load them into user-secrets, e.g. `dotnet user-secrets set "Mindbody:ApiKey" "$MINDBODY_API_KEY"` (same for
`SiteId`, `Username`, `Password` from `MINDBODY_SITE_ID`, `MINDBODY_USERNAME`, `MINDBODY_PASSWORD`), or set
`Mindbody__ApiKey` etc. in the environment. The integration tests read the `MINDBODY_*` variables directly.
