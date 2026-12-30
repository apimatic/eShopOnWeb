# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run alongside the one-time Catalog → Basket → Order flow. Maxio Advanced Billing is the
system of record; nothing about subscriptions is stored locally.

| Endpoint | Purpose |
| --- | --- |
| `GET  /api/subscription-plans` | Plans (products) in the configured product family |
| `POST /api/subscriptions` `{"planHandle":"eshop-pro"}` | Subscribe the caller (idempotent per user + plan) |
| `GET  /api/my-subscriptions` | The caller's subscriptions |
| `POST /api/subscriptions/{subscriptionId}/switch` `{"planHandle":"basic-plan"}` | Move a subscription to another plan, effective now |
| `POST /api/subscriptions/{subscriptionId}/cancel` | Cancel a subscription, effective now (idempotent) |

Every endpoint requires a JWT from `POST /api/authenticate`. The caller's identity comes from the token, and a
caller can only see or change their own subscriptions. Errors come back as `{"StatusCode":…,"Message":…}`:
400 invalid plan, 404 unknown subscription, 409 the subscription has ended, 422 Maxio refused the request
(Maxio's message is included), 503 Maxio unavailable or the result unconfirmed (safe to retry).

The app captures no payment method, so subscriptions use invoice-style collection: `remittance` on Relationship
Invoicing sites, `invoice` on statement-based sites, detected from the site. The shopper is invoiced and nothing
is charged automatically.

### Configuration

Settings bind from the `Maxio:` section. The host refuses to start if a required setting is missing.

| Key | Required | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | Site API key. **Secret**: keep it in user-secrets or the environment, never in a file. |
| `Maxio:Subdomain` | yes, unless `BaseUrl` is set | Site subdomain; the API address is `https://{subdomain}.chargify.com` (EU: `…ebilling.maxio.com`). |
| `Maxio:ProductFamilyHandle` | yes | Product family whose products are offered as plans. |
| `Maxio:BaseUrl` | no | Used verbatim as the API base address instead of the subdomain-derived one. |
| `Maxio:Environment` | no | `US` (default) or `EU` hosting region. |

Local development (values come from your shell, never from the repository):

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

Elsewhere, use environment variables such as `Maxio__ApiKey`, or your secret store.

### Building

The Maxio .NET SDK is not on NuGet. It ships as source with the maxio Claude Code plugin and is referenced by
`MaxioSdkProject` in `PublicApi.csproj`, which defaults to a sibling `marketplace/plugins/maxio/...` checkout.
Point it elsewhere with `dotnet build -p:MaxioSdkProject=<path>/MaxioAdvancedBilling.csproj`. Building the SDK
needs the .NET 10 SDK; `global.json` rolls forward to it, and the projects still target `net8.0`. The PublicApi
Docker image will not build until the SDK is available inside the Docker build context.
