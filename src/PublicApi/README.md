# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

`/api/studio/*` endpoints (classes, session times, bookings, cancellations, trainers, admin booking) call Mindbody through its C# SDK.
The app refuses to start unless these settings are present (the `Mindbody:` section):

| Key | Purpose |
| --- | --- |
| `Mindbody:ApiKey`, `Mindbody:SiteId`, `Mindbody:Username`, `Mindbody:Password` | credentials of the studio (sandbox) site and its staff user |
| `Mindbody:BaseUrl` | optional; used verbatim as the API base address when set |

Load them with .NET user-secrets (`dotnet user-secrets set "Mindbody:ApiKey" ... --project src/PublicApi`) or any other configuration source; never put values in `appsettings*.json`.
Integration tests read the same four values from the environment variables `MINDBODY_API_KEY`, `MINDBODY_SITE_ID`, `MINDBODY_USERNAME` and `MINDBODY_PASSWORD`.
