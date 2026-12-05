# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

The studio endpoints under `/api/studio` call Mindbody through the MINDBODY Public API .NET SDK. Settings come from the
`Mindbody:` configuration section — `ApiKey`, `SiteId`, `Username`, `Password` and the optional `BaseUrl` (used verbatim as
the API address when set). The host refuses to start when one of the first four is missing or blank. Keep the values out of
the repository, for example with user-secrets:

```
dotnet user-secrets set "Mindbody:ApiKey" "<value>" --project src/PublicApi
```

or the `Mindbody__ApiKey` style environment variables. See `mindbody-public-api-plan.md` for the design.
