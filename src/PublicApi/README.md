# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Maxio subscription billing

Recurring subscriptions (Maxio Advanced Billing is the system of record) are exposed on this API, in parallel to the
catalog/basket/order flow. All endpoints need a JWT (`POST /api/authenticate`).

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans of the configured product family |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | Subscribe (201 new, 200 repeat: same subscription returned) |
| `GET /api/my-subscriptions` | Caller's subscriptions (plan, price, state, next billing date) |
| `POST /api/subscriptions/{id}/switch` `{ "planHandle": "..." }` | Move to another plan |
| `POST /api/subscriptions/{id}/cancel` | Cancel immediately |

Configuration (`Maxio:` section; never commit values):

```
dotnet user-secrets set "Maxio:ApiKey" "<key>"            --project src/PublicApi   # env: Maxio__ApiKey
dotnet user-secrets set "Maxio:Subdomain" "<site>"        --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "<family-handle>" --project src/PublicApi
# optional: Maxio:BaseUrl (used verbatim), Maxio:PaymentCollectionMethod (default remittance),
#           Maxio:AttemptTimeoutSeconds (10), Maxio:CallBudgetSeconds (30)
```

The host refuses to start when a required value is missing. The project references the Maxio SDK source from the
Maxio plugin by relative path (see `PublicApi.csproj`); re-point it if the plugin lives elsewhere.
