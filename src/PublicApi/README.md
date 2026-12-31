# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run alongside the basket and order flow. Maxio is the system of record.

| Endpoint (JWT bearer) | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans in the configured product family |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | Subscribe the caller: `201` new, `200` already subscribed |
| `GET /api/my-subscriptions` | The caller's subscriptions |

Other `POST` results: `404` unknown plan, `422` refused by Maxio (the reason is in the message), `409` the same
request is still being processed, `503` Maxio unavailable or the outcome not yet known (check
`my-subscriptions`; repeating the request is safe), `502` the billing credentials or settings are wrong.

### Configuration

The host refuses to start without these. Keep the API key in user-secrets or a secret store, never in a file
in the repository.

| Key | Meaning |
| --- | --- |
| `Maxio:ApiKey` | Site API key |
| `Maxio:Subdomain` | Site subdomain |
| `Maxio:ProductFamilyHandle` | Product family whose products are offered as plans |
| `Maxio:BaseUrl` | Optional. Used as the API base address instead of the one derived from the subdomain |

Subscriptions are created with `remittance` (invoice) collection, so no card is captured.

### Building

The Maxio .NET SDK is not on NuGet. `PublicApi.csproj` references its source where it is installed; point the
`MaxioSdkProject` MSBuild property (or environment variable) at your copy of `MaxioAdvancedBilling.csproj`.
The SDK needs the .NET 10 SDK to build.
