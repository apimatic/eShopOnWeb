# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

`/api/studio/*` endpoints talk to Mindbody through the C# SDK shipped with the `mindbody` plugin. Settings are read from the
`Mindbody:` section: `ApiKey`, `SiteId`, `Username`, `Password`, and the optional `BaseUrl` (used verbatim as the API's base
address when set). The host refuses to start when one of the four credentials is blank. Keep the values out of the repository:

```
dotnet user-secrets set "Mindbody:ApiKey" "<value>" --project src/PublicApi
```

(likewise `SiteId`, `Username`, `Password`). `PublicApi.csproj` references the SDK project by a path into the plugin's install
directory, so re-point that `ProjectReference` where the plugin is installed on another machine.
