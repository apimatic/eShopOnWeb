# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

`/api/studio/*` talks to Mindbody through the MindbodyPublicApi .NET SDK (a project reference to the SDK source that ships with the `mindbody` plugin; re-point it with `dotnet remove/add reference` if the plugin lives elsewhere).

Settings, section `Mindbody:` (no value is kept in the repo; the app refuses to start when one of the first four is missing):

| Key | |
| --- | --- |
| `Mindbody:ApiKey`, `Mindbody:SiteId`, `Mindbody:Username`, `Mindbody:Password` | required |
| `Mindbody:BaseUrl` | optional; used verbatim as the API base address instead of the public one |

Load them with `dotnet user-secrets set "Mindbody:ApiKey" "<value>"` (Development), or as `Mindbody__ApiKey` etc. environment variables elsewhere.
