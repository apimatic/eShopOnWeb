# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run alongside the one-time Catalog → Basket → Order flow. Maxio Advanced Billing is the system of record, and nothing about subscriptions is stored locally. All three endpoints need a JWT from `POST /api/authenticate`, and the shopper is the token's user name.

| Endpoint | What it does |
| --- | --- |
| `GET /api/subscription-plans` | The non-archived products in the configured product family. `truncated` is true if the catalog was too large to read in full. |
| `POST /api/subscriptions` `{ "planHandle": "eshop-pro" }` | Ensures a Maxio customer for the shopper, subscribes them, and returns plan, price, state and next billing date. Idempotent per (shopper, plan). |
| `GET /api/my-subscriptions` | The shopper's subscriptions as Maxio holds them. |

### Configuration (`Maxio` section, never committed)

| Key | Meaning |
| --- | --- |
| `Maxio:ApiKey` | Site API key (secret). |
| `Maxio:Subdomain` | Site subdomain. The base address `https://{subdomain}.chargify.com` is derived from it. |
| `Maxio:ProductFamilyHandle` | Handle of the product family whose products are the offered plans. |
| `Maxio:BaseUrl` | Optional. When set, it is used verbatim as the API base address and `Subdomain` is ignored. |

The host refuses to start if a required key is missing. In development, load the keys into user-secrets from the environment:

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

Elsewhere, use environment variables (`Maxio__ApiKey`, …) or a secret store.

### Behaviour worth knowing

- **Idempotency:** the Maxio customer `reference` is derived from the user name, and the subscription `reference` from (customer, plan); see `Billing/Maxio/MaxioReferences.cs`. Every subscribe looks the record up before writing. A refused, dropped or timed-out write is settled by looking it up again. Double clicks, retries and restarts therefore converge on one customer and one subscription per plan.
- **Collection method:** the storefront captures no card, so subscriptions are billed by invoice. That means `remittance` on Relationship Invoicing sites, or `invoice` on legacy Statements sites, detected via the site settings.
- **SDK reference:** the Maxio .NET SDK is not on NuGet. It ships as source in the `maxio` Claude Code plugin, and `PublicApi.csproj` references it through the `MaxioSdkProject` MSBuild property. On another machine or CI runner, pass `-p:MaxioSdkProject=<path>/MaxioAdvancedBilling.csproj`.
