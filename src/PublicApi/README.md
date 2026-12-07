# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

`/api/studio/*` talks to Mindbody through the Mindbody C# SDK (a project reference to the SDK shipped with the
**mindbody** plugin, so it builds only where that plugin is installed; building needs the .NET 10 SDK).
Settings live in the `Mindbody:` section: `Mindbody:ApiKey`, `Mindbody:SiteId`, `Mindbody:Username`,
`Mindbody:Password` (required - the host refuses to start without them) and `Mindbody:BaseUrl` (optional,
used verbatim as the API base address). Load them with `dotnet user-secrets set "Mindbody:ApiKey" ...` from
`src/PublicApi`; never put values in a file. Run the app with `UseOnlyInMemoryDatabase=true` for a quick local start.
