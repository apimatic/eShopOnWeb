# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

`/api/studio/*` endpoints talk to Mindbody through the SDK in the `mindbody` plugin. Settings live in the `Mindbody:` section:
`Mindbody:ApiKey`, `Mindbody:SiteId`, `Mindbody:Username`, `Mindbody:Password` and the optional `Mindbody:BaseUrl` (used verbatim as the API base address when set).
The host refuses to start when one of the four secrets is missing or blank. Keep the values out of the repository: for local runs use
`dotnet user-secrets set "Mindbody:ApiKey" "<value>" --project src/PublicApi` (and likewise for the other keys); elsewhere use
environment variables such as `Mindbody__ApiKey`. The SDK project reference points into the plugin's install directory and is local to the machine.
