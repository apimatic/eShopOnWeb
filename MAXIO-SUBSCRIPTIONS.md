# Maxio subscription billing (PublicApi)

Recurring subscriptions, with Maxio Advanced Billing as system of record, parallel to the Catalog/Basket/Order flow.

## Configuration (`Maxio:` section)

| Key | Source | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` | required |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | required (site subdomain) |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | required; plans offered = this family's plans |
| `Maxio:BaseUrl` | – | optional; used verbatim as API base address when set |

The host refuses to start if a required value is blank. Load values into user-secrets with
`scripts/load-maxio-secrets.sh` (no values are stored in the repo). Outside Development, supply `Maxio__ApiKey` etc. as environment variables.
The API key is read once at startup; rotating it needs a restart.

The Maxio SDK is referenced from the maxio plugin by a local `ProjectReference` in `src/PublicApi/PublicApi.csproj`
(path is machine-specific: re-point it with `dotnet remove/add reference` if the plugin lives elsewhere).
`global.json` uses `rollForward: latestMajor`.

## Endpoints (JWT bearer from `POST /api/authenticate`)

- `GET  /api/subscription-plans`
- `POST /api/subscriptions` body `{"planHandle":"..."}` (optional; default = family's most expensive plan)
- `GET  /api/my-subscriptions`
- `POST /api/subscriptions/{subscriptionId}/switch` body `{"planHandle":"..."}`
- `POST /api/subscriptions/{subscriptionId}/cancel`

Behaviour: plan handles must belong to the configured family (400 otherwise); a subscription that is not the caller's is a 404;
repeats (double-click, retry, dropped connection) converge on one Maxio customer/subscription and every caller gets the success.
Subscriptions are created with collection method `remittance` (no card required). Maxio failures map to 422 (refused), 502/503/504 (provider side).
