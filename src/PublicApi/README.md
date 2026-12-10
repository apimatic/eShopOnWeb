# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

`/api/studio/...` endpoints list classes and one-to-one session times, book and cancel them, and give front-desk
operators the trainer list and a way to book a shopper into a class. They call Mindbody through the C# SDK from the
`mindbody` plugin (a `ProjectReference` to the plugin's SDK source, so the plugin must be installed where this builds).

Settings (the `Mindbody:` section; the host refuses to start if one is missing or blank):
`Mindbody:ApiKey`, `Mindbody:SiteId`, `Mindbody:Username`, `Mindbody:Password`, and the optional
`Mindbody:BaseUrl` (used verbatim as the API's base address when set).

For development put the sandbox values in user-secrets, e.g. `dotnet user-secrets set "Mindbody:ApiKey" "<value>"`
(never in a file in the repository). The integration tests run against the sandbox and read `MINDBODY_API_KEY`,
`MINDBODY_SITE_ID`, `MINDBODY_USERNAME` and `MINDBODY_PASSWORD` from the environment.
