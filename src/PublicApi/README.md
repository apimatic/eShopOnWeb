# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

`/api/studio/*` calls Mindbody through the Mindbody .NET SDK. Settings come from the `Mindbody:` configuration section:
`Mindbody:ApiKey`, `Mindbody:SiteId`, `Mindbody:Username`, `Mindbody:Password` and the optional `Mindbody:BaseUrl`
(used verbatim as the API base address when set). The host refuses to start when one of the first four is blank.

Never put the values in a file in this repository. For development load them into user-secrets, e.g.
`dotnet user-secrets set "Mindbody:ApiKey" "<value>" --project src/PublicApi` (likewise for the other keys);
the integration tests read the `MINDBODY_API_KEY`, `MINDBODY_SITE_ID`, `MINDBODY_USERNAME` and `MINDBODY_PASSWORD`
environment variables and run against the Mindbody sandbox site.
