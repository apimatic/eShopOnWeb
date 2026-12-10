# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

`/api/studio/*` endpoints book studio classes and one-to-one sessions through Mindbody (see `StudioEndpoints/`).
Settings come from the `Mindbody:` section: `ApiKey`, `SiteId`, `Username`, `Password` and the optional `BaseUrl`
(used verbatim as the API's base address). The app refuses to start when one of the first four is missing. Keep the
values out of the repository, e.g. `dotnet user-secrets set "Mindbody:ApiKey" "<value>"` in `src/PublicApi`.
