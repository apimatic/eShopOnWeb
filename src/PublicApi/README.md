# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

Studio classes, one-to-one sessions, clients and bookings live in Mindbody and are reached through the Mindbody C# SDK.

Settings (section `Mindbody:`; the host refuses to start when one of the first four is missing or blank):
`Mindbody:ApiKey`, `Mindbody:SiteId`, `Mindbody:Username`, `Mindbody:Password`, and the optional `Mindbody:BaseUrl`
(used verbatim as the API base address when set). Keep them in .NET user-secrets (`dotnet user-secrets set "Mindbody:ApiKey" ...`)
or the host environment (`Mindbody__ApiKey`, ...); never in a file in the repository.

| Route | Who | Notes |
| --- | --- | --- |
| `GET api/studio/classes?from&to` | signed-in shopper | default: today and the next 7 days; `isComplete`/`nextOffset` say if the list was cut short |
| `GET api/studio/slots?sessionTypeId&from&to` | signed-in shopper | every start time offered each day, trainer free or not |
| `POST api/studio/class-bookings` | signed-in shopper | `{ classId }`; first booking also needs `homeLocationId, streetAddress, city, state, postalCode, dateOfBirth, mobilePhone, referredBy` (flat or in `newClient`) |
| `POST api/studio/appointment-bookings` | signed-in shopper | `{ sessionTypeId, startTime, locationId, staffId? }` + the same first-booking details |
| `DELETE api/studio/class-bookings/{bookingId}`, `DELETE api/studio/appointment-bookings/{bookingId}` | the booking's owner | `204`, also when resent |
| `GET api/studio/admin/trainers` | Administrators | every trainer with all contact details |
| `POST api/studio/admin/class-bookings` | Administrators | `{ shopper: <user name>, classId }` |

Times are ISO-8601 with the studio's UTC offset. A request the app cannot carry out answers `4xx` with `{ "message", "code" }`;
`503` (with `Retry-After`) means the studio system did not answer. A repeated booking request is one booking and gets the same `201`.
The `StudioClaims`/`StudioClients` tables (migration `AddStudioBookings`) hold the duplicate-prevention claims and the user-to-client mapping.
The SDK is a local `ProjectReference` into the Mindbody plugin's `sdk/dotnet` folder, so building needs that plugin installed at the same path.
