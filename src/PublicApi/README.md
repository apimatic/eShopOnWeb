# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

The `/api/studio/...` endpoints call Mindbody through the Mindbody C# SDK. Settings are read from the `Mindbody:` section:
`Mindbody:ApiKey`, `Mindbody:SiteId`, `Mindbody:Username`, `Mindbody:Password` and the optional `Mindbody:BaseUrl`
(used verbatim as the API base address when set). The host refuses to start when a required one is blank.
Optional tuning: `Mindbody:TotalBudgetSeconds`, `Mindbody:MaxPages`, `Mindbody:MaxSlots`, `Mindbody:ZoneRefreshHours`.

Keep the values out of the repository, for example with user-secrets:

```
dotnet user-secrets set "Mindbody:ApiKey" "<value of MINDBODY_API_KEY>" --project src/PublicApi
dotnet user-secrets set "Mindbody:SiteId" "<value of MINDBODY_SITE_ID>" --project src/PublicApi
dotnet user-secrets set "Mindbody:Username" "<value of MINDBODY_USERNAME>" --project src/PublicApi
dotnet user-secrets set "Mindbody:Password" "<value of MINDBODY_PASSWORD>" --project src/PublicApi
```

The tests in `tests/PublicApiIntegrationTests/StudioEndpoints` call the real Mindbody sandbox with those settings.
The SDK is referenced from the mindbody plugin by path, so building needs the plugin installed at that path.
