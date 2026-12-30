# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

`SubscriptionEndpoints/` exposes recurring subscriptions, with Maxio Advanced Billing as the system of record
(`Billing/MaxioSubscriptionBillingService.cs`). Every route requires a JWT from `POST api/authenticate`.

| Route | Purpose |
| --- | --- |
| `GET api/subscription-plans` | Plans = non-archived products of the configured product family |
| `POST api/subscriptions` `{ "planHandle": "..." }` | Ensure the Maxio customer, subscribe (idempotent per shopper + plan) |
| `GET api/my-subscriptions` | The caller's subscriptions in any state |
| `POST api/subscriptions/{id}/switch` `{ "planHandle": "..." }` | Immediate plan change |
| `POST api/subscriptions/{id}/cancel` | Immediate cancellation |

Configuration (section `Maxio`; the host refuses to start without the required ones). Never put values in a
file in this repository. Use user-secrets locally and environment variables (`Maxio__ApiKey`, …) or a secret
store when deployed:

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
# optional: "Maxio:BaseUrl" is used verbatim instead of https://{subdomain}.chargify.com
```

Subscriptions are created with invoice-based collection (`remittance` or `invoice`, depending on the site's
architecture), so no card is captured. The Maxio SDK is referenced as a project from the locally installed
maxio Claude Code plugin. Re-point the `ProjectReference` in `PublicApi.csproj` if the plugin lives elsewhere.
