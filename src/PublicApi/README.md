# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans of the configured product family |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | Subscribe the signed-in user. 201 new, 200 already subscribed, 202 not yet confirmed |
| `GET /api/my-subscriptions` | The signed-in user's subscriptions, with state and next billing date |

All three need a bearer token from `POST /api/authenticate`. Maxio is the system of record; subscriptions are billed by invoice (no card is captured).

**Settings.** PublicApi does not start without them. Keep the key in user-secrets or a secret store, never in this repository.

| Key | Meaning |
| --- | --- |
| `Maxio:ApiKey` | API key of the site |
| `Maxio:Subdomain` | Site subdomain |
| `Maxio:ProductFamilyHandle` | Product family whose products are the plans |
| `Maxio:BaseUrl` | Optional. Used as the API base address instead of the subdomain's |
| `Maxio:Environment` | Optional. `US` (default) or `EU` |

```
dotnet user-secrets set "Maxio:ApiKey" "<value>" --project src/PublicApi
```

**Build dependency.** `Infrastructure.csproj` references the Maxio .NET SDK source shipped with the `maxio-advanced-billing` plugin, by a relative path outside this repository. The solution needs the .NET 10 SDK and builds only where that path exists, so the Docker images and CI do not build until the reference points at a copy available to them.
