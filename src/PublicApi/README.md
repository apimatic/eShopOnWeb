# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

An additive, JWT-authenticated subscription capability alongside the existing one-time catalog flow:

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans in the configured Maxio product family (handle, name, price, interval); `truncated` flags a bounded page walk. |
| `POST /api/subscriptions` | Enrolls the caller. Optional JSON body `{"planHandle":"..."}`; when omitted, the seeded default plan is used if the family offers it, otherwise the first plan. Repeating a subscription replays the existing one (`alreadySubscribed: true`). |
| `GET /api/my-subscriptions` | The caller's subscriptions as held by Maxio, with plan, price, state, next billing date and `truncated`. |

Configuration is bound from the `Maxio:` section with the keys `Maxio:ApiKey`, `Maxio:Subdomain`,
`Maxio:ProductFamilyHandle` and the optional verbatim override `Maxio:BaseUrl`. In development,
load them with `dotnet user-secrets set` from the `MAXIO_*` environment variables; in deployment,
use `Maxio__*` environment variables or your secret store. Missing required values stop startup.
The Maxio SDK is referenced as a project reference into the installed plugin (not copied here),
so a build on another machine needs that plugin installed and the reference re-pointed.

Repeating a subscribe request is safe: an app-owned primary-key claim stops concurrent
double-clicks before Maxio is called, and writes with an unknown outcome are reconciled by
deterministic provider references. With `UseOnlyInMemoryDatabase=true`, claims do not survive a
restart; `AddSubscriptions` is the SQL Server migration for a persistent deployment.

