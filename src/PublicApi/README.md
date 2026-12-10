# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Studio bookings (Mindbody)

`StudioEndpoints/` adds the studio's classes, session times, bookings and trainers under `/api/studio/` on top of Mindbody.

Settings come from the `Mindbody:` configuration section: `Mindbody:ApiKey`, `Mindbody:SiteId`, `Mindbody:Username`,
`Mindbody:Password` and the optional `Mindbody:BaseUrl` (used verbatim as the API base address when set). The host refuses to
start when one of the first four is missing. For development, load them into user-secrets (never into a file of the repo):

```
dotnet user-secrets set "Mindbody:ApiKey" "<value of MINDBODY_API_KEY>"   # likewise SiteId, Username, Password
```

The integration tests in `tests/PublicApiIntegrationTests/StudioEndpoints` call the real Mindbody sandbox.
