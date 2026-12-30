# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run alongside the one-time Catalog → Basket → Order flow. Maxio Advanced Billing is the
system of record: nothing about a subscription is stored locally.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans in the configured product family (`truncated` is true if the list was cut short) |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | Subscribe; 201 when created, 200 with the existing subscription on a repeat |
| `GET /api/my-subscriptions` | The caller's subscriptions, newest first |
| `POST /api/subscriptions/{subscriptionId}/switch` `{ "planHandle": "..." }` | Move a subscription to another plan |
| `POST /api/subscriptions/{subscriptionId}/cancel` | Cancel a subscription immediately |

All endpoints require a JWT from `POST /api/authenticate`. The caller's identity comes from the token. A subscription
that is not the caller's is reported as 404. Errors come back as `{ statusCode, message, errors[] }`: 400 for an invalid
request, 404 for not found, 409 for a wrong state, 422 when Maxio refuses (its reasons in `errors`), and 503 with
`Retry-After` when Maxio is unavailable or a write's outcome could not be confirmed.

### Configuration (`Maxio:` section)

| Key | Required | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | Maxio API key (secret) |
| `Maxio:Subdomain` | unless `BaseUrl` is set | Maxio site subdomain |
| `Maxio:ProductFamilyHandle` | yes | Product family whose plans are offered |
| `Maxio:BaseUrl` | no | Used verbatim as the API base address instead of deriving one from the subdomain |
| `Maxio:Environment` | no | Hosting region: `US` (default) or `EU` |
| `Maxio:AttemptTimeoutSeconds` / `Maxio:RequestBudgetSeconds` / `Maxio:MaxPlanPages` | no | Defaults 10 / 30 / 10 |

The host refuses to start if a required key is missing. Never put values in `appsettings*.json`. In development, load
them into user-secrets from the environment:

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
dotnet user-secrets set "Maxio:Environment" "$MAXIO_ENVIRONMENT"
```

Elsewhere, use environment variables (`Maxio__ApiKey`, …) or a secret store.

The Maxio .NET SDK is referenced as a project inside the locally installed `maxio` Claude Code plugin
(`PublicApi.csproj`). A machine without the plugin at that path, including CI and the Docker build, must re-point
that `ProjectReference`.
