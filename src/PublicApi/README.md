# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

`/api/studio/...` endpoints (classes, session times, bookings, cancellations, trainers, front-desk bookings) call the
Mindbody Public API through the C# SDK. The host refuses to start unless these settings are present:

| Key | Meaning |
| --- | --- |
| `Mindbody:ApiKey` | API key |
| `Mindbody:SiteId` | Site id |
| `Mindbody:Username` | Staff login used to issue the user token |
| `Mindbody:Password` | Its password |
| `Mindbody:BaseUrl` | Optional. When set it is used verbatim as the API base address |

Keep them out of the repository, for example with user-secrets:

```
dotnet user-secrets set "Mindbody:ApiKey" "<value>" --project src/PublicApi
```

Bookings are claimed in the catalog database (`StudioClients`, `StudioBookings`) before Mindbody is called, so a retried
request is answered with the same booking. Apply the `StudioBookings` migration to a SQL Server database.
