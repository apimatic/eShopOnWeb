# Subscription billing

This is a separate purchase path. Maxio Advanced Billing owns the catalog, customer references, recurring invoices and subscription state. No basket, order or local subscription row is created.

## Configuration

Set `Maxio:ApiKey`, `Maxio:Subdomain` and `Maxio:ProductFamilyHandle` in PublicApi user-secrets for development. `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN` and `MAXIO_DEFAULT_PRODUCT_FAMILY` are fallbacks, respectively. `Maxio:BaseUrl` optionally replaces the entire derived origin (including support for a path prefix); use a trusted HTTPS endpoint because it receives the API key. Test or live mode belongs to the Maxio site, not a URL switch. Only use a test site for development.

## Try it in PublicApi Swagger

1. In Git Bash run `UseOnlyInMemoryDatabase=true DOTNET_ROLL_FORWARD=Major dotnet run --project src/PublicApi --launch-profile PublicApi`. Open `/swagger` on the printed HTTPS address.
2. `POST /api/authenticate` with the seeded demo credentials. In **Authorize**, enter `Bearer ` followed by the returned `token`. A cookie alone won't work.
3. `GET /api/subscription-plans` lists non-archived, card-optional products with handles from the configured family. Prices are integer cents in the site currency, per `interval` × `intervalUnit`.
4. `POST /api/subscriptions` with `{"productHandle":"<handle from plans>"}`. This creates a real sandbox subscription with **manual invoice collection**, not a card payment. Expect 201, then 200 with the same ID on replay. A different handle creates another subscription for that same customer.
5. `GET /api/my-subscriptions` reads current state from Maxio. `priceInCents` uses the subscribed price when available, not necessarily today's catalog price. `nextBillingDate` is Maxio's next assessment timestamp and can be null. An active subscription does not imply its invoice is paid.

Only a missing reference (404) permits a write. The immutable Identity user ID ties a customer to the account, not the caller's email or a client-supplied ID. Identity has no name fields, so new billing contacts use “eShop Shopper” with the account email. A unique reference per user and product handle prevents duplicate enrollment across processes. Replays return the existing subscription even if its state changed; reactivation isn't a new signup. After an uncertain outcome, check the account or retry the same handle. In-memory Identity generates new user IDs on restart; use persistent Identity and a private JWT signing key instead of the sample credentials for a deployed system.

Run `dotnet test tests/PublicApiIntegrationTests` for offline HTTP integration tests with a simulated billing server.

## Maxio contract

- Official .NET SDK: [authentication](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/README.md), [site](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/site.md), [family lookup and paging](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/list-products-for-product-family-input.md), [products](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/product.md).
- [Customer creation, lookup and subscriptions](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/customers.md), [subscription creation and lookup](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/subscriptions.md), [subscription fields](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/subscription.md), [unique references](https://docs.maxio.com/configuration/importing/import-advanced-billing-subscriptions).
- [Cardless signups](https://docs.maxio.com/getting-started/quick-start-guides/new-user-signups/create-subscriptions-inside-advanced-billing) and [collection methods](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/create-subscription.md): `remittance` on Relationship Invoicing, `invoice` on legacy Statements.
