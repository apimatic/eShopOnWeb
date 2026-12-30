# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscriptions (Maxio Advanced Billing)

Recurring billing runs in parallel to the cart/checkout flow; Maxio is the system of record.

Endpoints (JWT, identity = token's user name): `GET /api/subscription-plans`, `POST /api/subscriptions` `{ "planHandle": "..." }`,
`GET /api/my-subscriptions`, `POST /api/subscriptions/{id}/switch` `{ "planHandle": "..." }`, `POST /api/subscriptions/{id}/cancel`.

Configuration (`Maxio:` section; the app refuses to start without ApiKey, ProductFamilyHandle and Subdomain-or-BaseUrl):

```
dotnet user-secrets set "Maxio:ApiKey" "<key>"                 # from MAXIO_API_KEY
dotnet user-secrets set "Maxio:Subdomain" "<site>"             # from MAXIO_SITE_SUBDOMAIN
dotnet user-secrets set "Maxio:ProductFamilyHandle" "<handle>" # from MAXIO_DEFAULT_PRODUCT_FAMILY
# optional: Maxio:BaseUrl - used verbatim as the API base address instead of deriving one from the subdomain
```

Build/run on a machine with only the .NET 10 SDK: `global.json` rolls forward (`latestMajor`) and the host needs
`DOTNET_ROLL_FORWARD=Major`; use `UseOnlyInMemoryDatabase=true` when no SQL Server is available. The Maxio SDK is a
`ProjectReference` into the installed `maxio` plugin, so that path must exist on the building machine.
