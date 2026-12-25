# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscriptions

These JWT-only endpoints are independent of basket and order checkout. All prices and subscription states come from Maxio. The signup uses Maxio Relationship Invoicing (`remittance`), which issues invoices without capturing a card or marking them paid. Use a Maxio test-mode site for development, with Relationship Invoicing enabled and plans that allow enrollment without a card.

| Endpoint | Behavior |
| --- | --- |
| `GET /api/subscription-plans` | Lists enrollable plans in the configured product family at their default recurring price in the site's primary currency. |
| `POST /api/subscriptions` | Accepts `{"planHandle":"…"}`. Returns `201` on creation or `200` with the existing subscription on replay. |
| `GET /api/my-subscriptions` | Lists the signed-in shopper's plan subscriptions, including state, subscribed recurring price, and nullable `nextBillingAt` (Maxio's next assessment). Returns `[]` if the shopper has never subscribed. |

The customer's reference is derived from the immutable Identity user ID, not the username or email. The subscription reference is derived from that customer reference and the plan's handle. Maxio stores the references and enforces uniqueness; the app uses Maxio's duplicate-prevention token and looks up the reference after races or ambiguous responses. One user can subscribe to different plans, but repeated requests for the same plan return the same subscription, even after cancellation. Resubscribe, cancellation, card capture, and payment recording are outside this flow. Keep these Maxio references and plan handles stable; do not edit them manually. If a concurrent request is still processing and the result cannot yet be confirmed, the API returns `409`; check `GET /api/my-subscriptions`, then retry the same request if necessary.

### Verify locally

1. With the sandbox credentials in your shell environment, load them into the PublicApi user-secrets store (this example uses Bash). Do not put them in `appsettings.json` or commit them. `MAXIO_ENVIRONMENT` identifies the supplied environment; Maxio test mode is a setting of the site, not a different API hostname.

   ```bash
   dotnet user-secrets set 'Maxio:ApiKey' "$MAXIO_API_KEY" --project src/PublicApi
   dotnet user-secrets set 'Maxio:Subdomain' "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
   dotnet user-secrets set 'Maxio:ProductFamilyHandle' "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
   ```

   `Maxio:BaseUrl` is optional and overrides the subdomain-derived URL (`https://{subdomain}.chargify.com/`). It can include an API path prefix. Use HTTPS, or HTTP only for a loopback test double.

2. Check the development HTTPS certificate and start PublicApi on your assigned port. Stop other instances first. Keep this instance running for the entire walkthrough; the in-memory Identity store assigns the demo user a new ID on restart. Use a persistent Identity database outside of this walkthrough.

   ```bash
   dotnet dev-certs https --check --trust
   export ASPNETCORE_ENVIRONMENT=Development UseOnlyInMemoryDatabase=true DOTNET_ROLL_FORWARD=Major
   export API="https://localhost:${APP_PORT_BLOCK_BASE}"
   dotnet run --project src/PublicApi --no-launch-profile --urls "$API"
   ```

3. In the Swagger UI at `$API/swagger`, call `POST /api/authenticate` with `{"username":"demouser@microsoft.com","password":"Pass@word1"}`. In **Authorize**, enter `Bearer ` followed by the returned `token`. A storefront cookie is not a PublicApi token.
4. Call `GET /api/subscription-plans` and choose a returned handle. Call `POST /api/subscriptions` twice with that `planHandle`; expect `201` then `200` with the same subscription ID. Verify the plan, currency, recurring price, state, and next billing date. `GET /api/my-subscriptions` should show one matching record. Log in as the seeded admin (`admin@microsoft.com`, same demo password) to confirm that shopper's subscription isn't visible to another account.

Outside Development these endpoints require a private `Authentication:JwtSigningKey` of at least 32 bytes, supplied through a secure configuration provider. Configure the same key in Web if it issues tokens for this PublicApi. Remove or disable the seeded demo accounts and credentials before any real billing deployment.

Maxio contract references: [Authentication](https://developers.maxio.com/http/getting-started/authentication), [family product list](https://github.com/maxio-com/ab-php-sdk/blob/main/doc/controllers/product-families.md#list-products-for-product-family), [Create Customer](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/create-customer), [Create Subscription](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/create-subscription), [Find Subscription](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/find-subscription), [List Subscriptions](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/list-subscriptions), [duplicate prevention](https://developers.maxio.com/http/getting-started/about-the-api/duplicate-prevention), and [billing portal field notes](https://docs.maxio.com/getting-started/quick-start-guides/subscription-management/build-your-own-billing-portal-with-the-advanced-billing-api).

