# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Studio bookings (Mindbody)

The `/api/studio/...` endpoints call Mindbody through the SDK of the mindbody plugin. Settings live in the `Mindbody:` section:
`Mindbody:ApiKey`, `Mindbody:SiteId`, `Mindbody:Username`, `Mindbody:Password` and the optional `Mindbody:BaseUrl`
(the API's host root, used verbatim when set). The host refuses to start when a credential is missing.
Never put values in a file of this repository; load them into user-secrets, for example:

    dotnet user-secrets set "Mindbody:ApiKey" "<value of MINDBODY_API_KEY>" --project src/PublicApi

(and the same for `SiteId`, `Username`, `Password`). The integration tests in `tests/PublicApiIntegrationTests/StudioEndpoints` run against the Mindbody sandbox.
