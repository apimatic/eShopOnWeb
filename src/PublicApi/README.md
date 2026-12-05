# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

Routes under `/api/studio/` (classes, slots, class and appointment bookings, cancels; `admin/` routes need the Administrators role) call Mindbody through the mindbody plugin's C# SDK.

Settings come from the `Mindbody:` section: `ApiKey`, `SiteId`, `Username`, `Password` and the optional `BaseUrl` (used verbatim as the API base address when set). The host refuses to start when one of the first four is blank. Keep the values out of the repository, for example:

```
dotnet user-secrets set "Mindbody:ApiKey" "<value>" --project src/PublicApi
```

(and the same for `SiteId`, `Username`, `Password`). The integration tests read the sandbox credentials from the `MINDBODY_API_KEY`, `MINDBODY_SITE_ID`, `MINDBODY_USERNAME` and `MINDBODY_PASSWORD` environment variables. The project references the SDK source inside the plugin by path, so it builds only where the plugin is installed there.
