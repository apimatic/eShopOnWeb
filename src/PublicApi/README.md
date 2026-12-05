# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

`/api/studio/*` endpoints call Mindbody through the `MindbodyPublicApi` SDK (referenced as a local project reference to the
SDK that ships with the `mindbody` plugin - re-point it with `dotnet remove/add reference` where the plugin lives elsewhere).

Settings come from the `Mindbody:` section: `Mindbody:ApiKey`, `Mindbody:SiteId`, `Mindbody:Username`, `Mindbody:Password`
and the optional `Mindbody:BaseUrl` (used verbatim as the API base address when set). The host refuses to start when one of the
four credential parts is missing. Never commit the values; for development use user-secrets:

    dotnet user-secrets set "Mindbody:ApiKey" "<value>" --project src/PublicApi

(and likewise for the other keys); in a deployment use `Mindbody__ApiKey` etc. The sandbox site id is `-99`.
