# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

`/api/studio/*` talks to Mindbody through the plugin's C# SDK. Settings come from the `Mindbody:` section
(`ApiKey`, `SiteId`, `Username`, `Password`, and the optional `BaseUrl`, used verbatim when set); the host refuses to
start when one is missing. Keep the values out of the repository, for example with user-secrets:

```
dotnet user-secrets set "Mindbody:ApiKey" "<value>" --project src/PublicApi
```

(and likewise `Mindbody:SiteId`, `Mindbody:Username`, `Mindbody:Password`). The integration tests call the Mindbody sandbox.
The project references the SDK source that ships with the mindbody plugin, so the path in `PublicApi.csproj` is local to
the machine where the plugin is installed.
