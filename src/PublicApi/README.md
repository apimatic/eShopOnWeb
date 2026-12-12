# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run beside the one-time Catalog → Basket → Order flow. Maxio is the billing system of record.

| Endpoint | Auth | Purpose |
| --- | --- | --- |
| `GET /api/subscription-plans` | JWT | Non-archived products of the configured Maxio product family. `isPartial` is `true` when the listing hit its page cap. |
| `POST /api/subscriptions` `{ "planHandle": "eshop-pro" }` | JWT | Subscribes the caller. Returns `201 created`, `200 already_subscribed`, or `202 pending_confirmation` (Maxio did not confirm; settled automatically). |
| `GET /api/my-subscriptions` | JWT | The caller's subscriptions, read live from Maxio. |

**Configuration** — the `Maxio:` section. No values belong in this repository:

| Key | Required | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | Maxio API key. |
| `Maxio:Subdomain` | unless `Maxio:BaseUrl` is set | Site subdomain; the base URL becomes `https://<subdomain>.chargify.com`. |
| `Maxio:ProductFamilyHandle` | yes | Handle (not id) of the product family whose products are offered as plans. |
| `Maxio:BaseUrl` | no | When set, used verbatim as the API base address (EU sites, proxies, mocks). |

For local development, store them as user-secrets of this project (the API host refuses to start if any required key is missing):

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

Elsewhere, use host configuration, for example the environment variables `Maxio__ApiKey`, `Maxio__Subdomain` and so on.

**Behaviour worth knowing**

- One Maxio customer per eShop user. The customer `reference` is a hash of the user name, and the eShop e-mail is the customer e-mail. One subscription per user per plan: double-clicks and retries never create duplicates. Claims are primary-key rows in `CatalogContext` (`BillingCustomerLinks`, `SubscriptionClaims`; migration `AddSubscriptionBilling`). With `UseOnlyInMemoryDatabase=true` they last only for the process lifetime. After a restart, existing Maxio records are found by reference and reused.
- No payment method is collected. Subscriptions use invoice collection (`remittance` on Relationship Invoicing sites, `invoice` on statement-based sites): Maxio issues invoices instead of charging a card. Plans that require a card are refused with `422`.
- Creates are never resent automatically. When a create's outcome is unknown (connection lost), it is settled by re-reading Maxio. A background reconciler retries anything still unsettled every minute.
- The Maxio SDK is referenced as a project from the `maxio` Claude Code plugin (it is not on NuGet). Override its location with `-p:MaxioSdkProjectPath=<path>/MaxioAdvancedBilling.csproj` if your checkout differs. The PublicApi `Dockerfile` does not include it.
