# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Studio bookings (Mindbody)

The `/api/studio/...` endpoints (classes, session times, class and one-to-one bookings, cancellations, and the
front-desk trainer list and booking on behalf of a shopper) call Mindbody through its .NET SDK.

Settings come from the `Mindbody:` configuration section - `Mindbody:ApiKey`, `Mindbody:SiteId`,
`Mindbody:Username`, `Mindbody:Password` and the optional `Mindbody:BaseUrl` (used verbatim as the API's base
address when set). The host refuses to start while the first four are missing. Never put their values in the
repository; load them into user-secrets, for example from the sandbox environment variables:

```
dotnet user-secrets set "Mindbody:ApiKey"   "$MINDBODY_API_KEY"   --project src/PublicApi
dotnet user-secrets set "Mindbody:SiteId"   "$MINDBODY_SITE_ID"   --project src/PublicApi
dotnet user-secrets set "Mindbody:Username" "$MINDBODY_USERNAME"  --project src/PublicApi
dotnet user-secrets set "Mindbody:Password" "$MINDBODY_PASSWORD"  --project src/PublicApi
```

The booking claims live in two new tables of the identity database (`StudioClients`, `StudioBookings`; migration
`StudioBookings`). The SDK is referenced from the Mindbody plugin's source on the build machine
(`dotnet add reference .../sdk/dotnet/src/MindbodyPublicApi/MindbodyPublicApi.csproj`), so a machine without the plugin
must re-point that `ProjectReference`. See `mindbody-public-api-plan.md` at the repository root for the contract
sheet and the decisions.
