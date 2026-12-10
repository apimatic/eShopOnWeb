# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio)

Subscriptions are billed through Maxio Advanced Billing (the system of record); the API stores nothing
about them. Endpoints: `GET /api/plans`, `POST /api/subscriptions`, `GET /api/subscriptions/{id}`,
`POST /api/subscriptions/{id}/{pause|resume|cancel|restart|switch}`, `GET /api/subscriptions/{id}/usage?date=YYYY-MM-DD`,
and for administrators `POST /api/admin/plans`, `POST /api/admin/plans/{planId}/currency-prices`,
`PUT /api/admin/subscriptions/{id}/next-billing-date`.

Settings come from the `Maxio:` configuration section — `Maxio:ApiKey`, `Maxio:Subdomain`,
`Maxio:Environment` (`US` or `EU`) and the optional `Maxio:BaseUrl` (used verbatim as the API base
address when set). The host refuses to start when one of the first three is missing. Keep the values out of the
repository: load them into user-secrets, e.g.

```
dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi
```

or supply them as `Maxio__ApiKey`, `Maxio__Subdomain`, `Maxio__Environment` environment variables.
The integration tests in `tests/PublicApiIntegrationTests/BillingEndpoints` call the real Maxio sandbox
site configured this way.

The project references the Maxio .NET SDK by a local path to the maxio plugin's `sdk/dotnet` source; re-point the
`ProjectReference` in `PublicApi.csproj` where the plugin is installed elsewhere. A new table `MaxioWriteClaims`
(migration `AddMaxioWriteClaims`) guards against duplicate writes.
