# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

`/api/studio/*` endpoints call the Mindbody Public API through the Mindbody C# SDK. Settings come from the `Mindbody:` section
(`ApiKey`, `SiteId`, `Username`, `Password`, and an optional `BaseUrl` that replaces the API's base address verbatim). None of
them is stored in the repository; load them into user-secrets, for example:

```
dotnet user-secrets set "Mindbody:ApiKey" "<value of MINDBODY_API_KEY>" --project src/PublicApi
```

(and likewise `Mindbody:SiteId`, `Mindbody:Username`, `Mindbody:Password`). The app refuses to start when one is missing. The
project references the SDK where the Mindbody plugin installs it (a path local to the machine), so re-point that
`ProjectReference` when the plugin lives elsewhere. See `mindbody-public-api-plan.md` for the design.
