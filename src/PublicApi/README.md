# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

`/api/studio/*` endpoints call Mindbody through the SDK. Settings come from the `Mindbody:` configuration section:
`Mindbody:ApiKey`, `Mindbody:SiteId`, `Mindbody:Username`, `Mindbody:Password` and the optional `Mindbody:BaseUrl`
override. Set them with `dotnet user-secrets set "Mindbody:ApiKey" ...` (never in a file in this repository); the app
refuses to start when one of the four required values is missing.
