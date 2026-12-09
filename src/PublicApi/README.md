# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

`StudioEndpoints/` serves `/api/studio/...` (classes, session times, booking, cancelling, and the administrator-only trainers list and booking for a shopper) through the Mindbody C# SDK that ships with the `mindbody` plugin. The SDK is referenced as a `ProjectReference` to the plugin's install directory, so the project builds only where that plugin is installed at that path; re-point the reference (`dotnet remove reference` / `dotnet add reference`) on another machine.

Settings are read from the `Mindbody:` section and the app refuses to start without the first four:

| Key | |
| --- | --- |
| `Mindbody:ApiKey`, `Mindbody:SiteId`, `Mindbody:Username`, `Mindbody:Password` | required; keep them in user-secrets or environment variables (`Mindbody__ApiKey`, ...), never in a file in the repository |
| `Mindbody:BaseUrl` | optional; used verbatim as the API base address instead of the public one |

The sandbox is selected by data (its site id and credentials), not by host. Example:
`dotnet user-secrets set "Mindbody:SiteId" "<site id>" --project src/PublicApi`.
The `StudioClients` and `StudioBookings` tables (migration `AddStudioBookings`) keep each shopper's Mindbody client and bookings; with `UseOnlyInMemoryDatabase=true` they live only as long as the process.
