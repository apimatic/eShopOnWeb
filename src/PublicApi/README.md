# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

The `/api/studio/...` endpoints call Mindbody through the Mindbody C# SDK. Settings come from the `Mindbody:` configuration section: `Mindbody:ApiKey`, `Mindbody:SiteId`, `Mindbody:Username`, `Mindbody:Password` (all required; the host refuses to start without them) and the optional `Mindbody:BaseUrl`, which when set is used verbatim as the API base address.

Keep the values out of the repository: for development load them into user-secrets, for example `dotnet user-secrets set "Mindbody:ApiKey" "<value>"` in `src/PublicApi`. The integration tests read `MINDBODY_API_KEY`, `MINDBODY_SITE_ID`, `MINDBODY_USERNAME` and `MINDBODY_PASSWORD` from the environment and run against the Mindbody sandbox.
