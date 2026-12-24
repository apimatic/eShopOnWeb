# Subscription billing in PublicApi

Maxio Advanced Billing owns the catalog, customer references, enrollment and current billing state. No subscription database or Web storefront cookie is involved. This flow uses **remittance** (invoice collection, no card capture). An active subscription is not proof of payment.

## Configure and run

Use a Maxio **test site**. In Development, PublicApi loads .NET user-secrets. To provision a new checkout from the supplied sandbox environment, run from the repository root in Bash:

```bash
dotnet user-secrets set Maxio:ApiKey "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set Maxio:Subdomain "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set Maxio:ProductFamilyHandle "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

The three environment variables are also fallbacks for missing configuration keys. `Maxio:BaseUrl` optionally replaces the entire derived `https://{subdomain}.chargify.com/` address, including any path prefix. Use HTTPS (HTTP is allowed only on loopback). Use the standard `Maxio__...` environment form to override user-secrets. The API key and site determine the target; an environment label alone does not switch sites.

```bash
UseOnlyInMemoryDatabase=true DOTNET_ROLL_FORWARD=Major dotnet run --project src/PublicApi --launch-profile PublicApi
```

Open `/swagger` on the HTTPS address printed by PublicApi. **Do not deploy the sample's public JWT signing key or seeded demo credentials to production.**

1. `POST /api/authenticate` with `{"username":"demouser@microsoft.com","password":"Pass@word1"}`. In Swagger **Authorize**, enter `Bearer ` followed by the response's `token`.
2. `GET /api/subscription-plans` returns `plans` from the configured family. Choose a `handle`. Prices are integer cents per `interval` / `intervalUnit`. Archived, handle-less and card-required plans are excluded.
3. `POST /api/subscriptions` with `{"productHandle":"<chosen handle>"}`. Optional `firstName` and `lastName` supply billing contact names on customer creation (defaults: “eShop Shopper” because Identity has no names). The server takes the user ID from the signed token and the email from Identity. No customer ID, price or email can be supplied by the caller.
4. Check `subscription.plan`, `currency`, `state` and `nextBillingDate` (Maxio's `next_assessment_at`, nullable). First creation returns `201`; repeating the request returns `200` with the same ID. `GET /api/my-subscriptions` returns `subscriptions` from Maxio for that account and family, or an empty list before enrollment.

The customer reference uses the immutable Identity ID. The subscription reference is deterministic per customer, family and product handle. One enrollment per shopper/plan is intentional: repeating an enrollment does not reactivate a canceled subscription. Different handles are separate enrollments, not upgrades. Maxio's unique references protect parallel writes across hosts. After an ambiguous POST the client re-reads by reference rather than automatically posting again. An unresolved provider failure returns `502` or `503`; repeat the same request to reconcile. Invalid plans return `400`, and rejected enrollments return `422`.

With in-memory Identity, restarting the process **recreates demo users with new IDs**. Maxio keeps the previous subscriptions. Use persistent Identity storage for durable account continuity.

## Verification and contract

`dotnet test tests/PublicApiIntegrationTests` uses an in-process HTTP handler, not a live billing site, for subscription tests. It exercises bearer auth, catalog validation, concurrent enrollment, response loss, upstream failures and account isolation.

Maxio sources: [authentication](https://developers.maxio.com/http/getting-started/authentication), [product family handles and pagination](https://github.com/maxio-com/ab-php-sdk/blob/main/doc/controllers/product-families.md#list-products-for-product-family), [customer creation and lookup](https://github.com/maxio-com/ab-php-sdk/blob/main/doc/controllers/customers.md), [create subscription](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/create-subscription), [unique subscription references](https://docs.maxio.com/configuration/importing/import-advanced-billing-subscriptions), [find by reference](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/find-subscription), [list customer subscriptions](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/list-customer-subscriptions), [subscription fields](https://github.com/maxio-com/ab-php-sdk/blob/main/doc/models/subscription.md).
