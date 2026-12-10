# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

`StudioEndpoints/` adds classes, session times, bookings, cancellations, trainers and front-desk bookings under `/api/studio/`,
backed by the Mindbody C# SDK (the `mindbody` plugin's `MindbodyPublicApi` project, referenced from `PublicApi.csproj`;
the reference path is local to the machine that has the plugin installed).

Settings are read from the `Mindbody:` section; the host refuses to start when one of the first four is missing or blank:

| Key | |
| --- | --- |
| `Mindbody:ApiKey`, `Mindbody:SiteId`, `Mindbody:Username`, `Mindbody:Password` | required |
| `Mindbody:BaseUrl` | optional; used verbatim instead of the public API address |

Keep the values out of the repository: load them into user-secrets, e.g. from the sandbox environment variables
(`MINDBODY_API_KEY`, `MINDBODY_SITE_ID`, `MINDBODY_USERNAME`, `MINDBODY_PASSWORD`):

```
dotnet user-secrets set "Mindbody:ApiKey" "$MINDBODY_API_KEY" --project src/PublicApi
```

(and likewise for the other keys). User-secrets are only loaded when `ASPNETCORE_ENVIRONMENT=Development`; elsewhere set the
keys as environment variables (`Mindbody__ApiKey`, ...). The studio ledger tables (`StudioClientLinks`, `StudioBookings`) live in
the identity database and arrive with the `StudioBookings` migration.
