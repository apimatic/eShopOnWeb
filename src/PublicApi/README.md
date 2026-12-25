# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscription billing

The JWT-authenticated subscription API runs alongside catalog, basket and order processing. Maxio owns customers, subscription state, payment collection and renewal schedules. This flow uses **remittance**: Maxio bills by invoice, and the customer remits payment manually. It does not collect a card, automatically charge a payment method, or treat an active subscription as proof that its invoice was paid. The Maxio site must use Relationship Invoicing and its signup configuration must allow invoiced enrollment without a card.

### Verify locally against the sandbox

1. Load the provisioned sandbox credentials into the PublicApi user-secret store, from the repo root (Git Bash):

   ```bash
   dotnet user-secrets set 'Maxio:ApiKey' "$MAXIO_API_KEY" --project src/PublicApi
   dotnet user-secrets set 'Maxio:Subdomain' "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
   dotnet user-secrets set 'Maxio:ProductFamilyHandle' "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
   ```

   Maxio identifies the sandbox by site, not by a separate hostname or API mode passed by the app. `MAXIO_ENVIRONMENT` describes the provisioned environment; point the subdomain at a Maxio test site. `Maxio:BaseUrl`, if set, overrides the derived `https://{Subdomain}.chargify.com/` address, including any path prefix. Leave it unset for the Maxio sandbox. Use an HTTPS override for any remote host (loopback HTTP is supported for local testing).

2. Check the developer certificate (`dotnet dev-certs https --check --trust`; run `dotnet dev-certs https --trust` if needed). Build and start PublicApi on its assigned HTTPS launch-profile port:

   ```bash
   dotnet build eShopOnWeb.sln
   UseOnlyInMemoryDatabase=true DOTNET_ROLL_FORWARD=Major dotnet run --project src/PublicApi --launch-profile PublicApi --no-build
   ```

3. Open `/swagger` on the PublicApi HTTPS address printed at startup. Call `POST /api/authenticate` with the seeded `demouser@microsoft.com` account and the local sample password (`DEFAULT_PASSWORD` in `AuthorizationConstants`). Copy the returned `token` into Swagger's **Authorize** dialog as `Bearer <token>`. A Web storefront cookie does not authenticate these routes.
4. Call `GET /api/subscription-plans`. It returns the configured family's unarchived products and their default recurring prices, currency and intervals. Select one of the returned handles.
5. Call `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}` (or another returned handle). Expect `201` for a new enrollment, with `id`, plan, recurring `priceInCents`, `currency`, `state`, `nextBillingAt`, and `paymentCollectionMethod`. For the seeded Pro plan, expect USD `29900`, `active`, a future billing date and `remittance`. Repeating the same request, including a concurrent double-click, returns the same subscription ID (`200` on replay). If Maxio is still processing the signup, the API returns `202` with `pending`; use `GET /api/my-subscriptions` to check for the billing date.
6. Call `GET /api/my-subscriptions`. It reads Maxio's current subscription data for the JWT account; a different account cannot see these subscriptions. Stop the PublicApi process when finished.

Automated endpoint tests use a fake Maxio transport and need no sandbox credentials:

```bash
dotnet test tests/PublicApiIntegrationTests --filter FullyQualifiedName~SubscriptionEndpointsTest
```

### Operational details

- Plan handles are stable inputs. Numeric product family and customer IDs are resolved through Maxio, never baked into the app. The API uses opaque, deterministic Maxio references derived from the eShop Identity user ID and the plan handle. Maxio's site-wide uniqueness protects both creates across requests and app instances; on an uncertain response or validation conflict, the API looks up the reference rather than issuing another create. A user can subscribe to multiple distinct plans, but submitting the same plan again returns the existing subscription (even if it was later canceled). Restarting in-memory Identity recreates demo users with new IDs, so they no longer see the previous run's Maxio records. Use the existing durable Identity database for a lasting account association.
- Newly issued JWTs carry an immutable account ID. Tokens issued before this change need to be obtained again. When billing is configured outside Development, PublicApi requires a private `Authentication:JwtSigningKey` of at least 32 bytes; configure the same value on Web if it issues JWTs for this API. Keep demo accounts and their published passwords out of production, restrict the Maxio API key to your server, and keep all secrets in the deployment secret store.
- Billing configuration is optional for the one-time commerce flow. Missing billing settings or transient provider failures return `503`; rejected enrollments return `422`. Vendor error payloads are not sent to the shopper. `nextBillingAt` comes from Maxio's `next_assessment_at` and can be null if Maxio does not schedule another assessment.

Contract references: [Maxio API authentication](https://developers.maxio.com/http/getting-started/authentication), [product family lookup](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/product-families/read-product-family), [family products](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/product-families/list-products-for-product-family), [product lookup](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/products/read-product-by-handle), [site details](https://github.com/maxio-com/ab-dotnet-sdk/blob/75cfa27875553be321a6a033c4b2b7bc2cad89ad/AdvancedBilling.Standard/Controllers/SitesController.cs), [create customer](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/create-customer), [customer lookup](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/read-customer-by-reference), [create subscription](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/create-subscription), [remittance billing](https://docs.maxio.com/billing/subscriptions/configuration/creating-subscriptions/create-a-subscription), [subscription reference uniqueness](https://docs.maxio.com/configuration/importing/import-advanced-billing-subscriptions#re-run-an-import-file), [subscription lookup](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/find-subscription), and [customer subscriptions](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/list-customer-subscriptions).

