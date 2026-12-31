# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

`SubscriptionEndpoints` lets a signed-in shopper subscribe to a recurring plan. It is independent of the basket and order flow. All three endpoints need a bearer token from `POST /api/authenticate`.

| Endpoint | Result |
|----------|--------|
| `GET /api/subscription-plans` | The products of the configured Maxio product family |
| `POST /api/subscriptions` with `{"planHandle": "..."}` | `201` with the new subscription, or `200` with the current one if the caller is already subscribed to that plan |
| `GET /api/my-subscriptions` | The caller's subscriptions, newest first, including ended ones |

Errors have a `StatusCode` and a `Message`: `400` missing plan or malformed body, `404` unknown plan, `422` refused by Maxio (for example, the plan requires a card), `503` Maxio unreachable or not configured. The cause of a `503` is in the log.

### Configuration

| Key | Meaning |
|-----|---------|
| `Maxio:ApiKey` | API key. Secret: keep it out of `appsettings*.json` |
| `Maxio:Subdomain` | Site, as in `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | Product family whose products are offered as plans |
| `Maxio:BaseUrl` | Optional. Replaces the address derived from the subdomain, e.g. for a site in Maxio's EU environment |

For development, use user-secrets (run from the repository root, in a POSIX shell):

    dotnet user-secrets set Maxio:ApiKey "$MAXIO_API_KEY" --project src/PublicApi
    dotnet user-secrets set Maxio:Subdomain "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
    dotnet user-secrets set Maxio:ProductFamilyHandle "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi

Elsewhere, use environment variables (`Maxio__ApiKey`, ...) or another configuration provider. Without configuration, only the subscription endpoints are affected.

### Design notes

- **Maxio is the only store.** There is no local mapping table. Customer and subscription references are derived from the user name and plan, so a shopper is recognized after a restart and by every app instance.
- **No duplicates.** Maxio accepts each reference once. Requests that race, or whose response was lost, resolve to the existing record. Failed reads are retried; failed creates are looked up by reference instead.
- **One current subscription per plan.** A paused or past-due subscription still counts as current. After it ends, subscribing again creates a new one. Different plans can be held side by side.
- **Invoiced, not charged.** No card is captured, so subscriptions to plans that don't require one use invoice collection (`remittance`, or `invoice` on legacy sites).
- The client in `Infrastructure/Billing` is written against the OpenAPI specification in `maxio-spec/`.
