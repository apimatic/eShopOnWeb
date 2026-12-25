# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Subscriptions are separate from baskets and orders. PublicApi reads plans and subscription state from Maxio and creates cardless, invoice-billed subscriptions. It does not collect payment details, change plans, or report metered usage.

### Configure and run locally

Use a Maxio **test site**. Supply these settings through PublicApi's [.NET user-secrets](https://learn.microsoft.com/aspnet/core/security/app-secrets) (or a deployment secret store). The app never reads the sandbox's uppercase credential variables directly.

| Setting | Source or purpose |
|---|---|
| `Maxio:ApiKey` | `MAXIO_API_KEY` |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` |
| `Maxio:BaseUrl` | Optional absolute API base address. Overrides subdomain derivation; include a trailing slash for a path prefix. HTTPS is required except for loopback test servers. |
| `Jwt:SigningKey` | A private, randomly generated signing secret of at least 32 bytes. The public demo signing key cannot authorize billing routes. If running Web and PublicApi together, give both hosts the same key so Blazor Admin's bearer tokens still work. |

Development verifies the target's test-mode flag through Maxio. Plan and family IDs are resolved from Maxio, not stored in configuration. Only unarchived plans from the configured family that don't require payment details or billing/shipping addresses are offered.

```bash
# Git Bash; use your assigned PublicApi launch profile ports.
dotnet dev-certs https --check --trust
UseOnlyInMemoryDatabase=true DOTNET_ROLL_FORWARD=Major dotnet run --project src/PublicApi --launch-profile PublicApi
```

### Verify in Swagger

1. Open `/swagger` on the PublicApi HTTPS address from the launch profile. Call `POST /api/authenticate` with the local `demouser@microsoft.com` demo account (`Pass@word1`). In Swagger's **Authorize** dialog, enter `Bearer <token>` from the response. A Web storefront cookie will not work here.
2. Call `GET /api/subscription-plans`. On the seeded catalog, `eshop-pro` is `29900` cents/month and `basic-plan` is `2900` cents/month. `GET /api/my-subscriptions` returns an empty list for a new account.
3. Call `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}`. The response contains `id`, `planHandle`, `planName`, `priceInCents`, `currency`, `state`, and `nextBillingDate`. Repeat the request and verify the ID is unchanged. A `202` means Maxio still reports `pending`; check **My Subscriptions** again for the confirmed state and billing date.
4. Call `GET /api/my-subscriptions` and match the ID to the enrollment response. Sign in as a different shopper to verify that the subscription isn't visible to them.

### Operational notes

- The Maxio customer reference comes from the immutable eShop Identity user ID. The API accepts only a product handle, not a customer ID, email, or price. Maxio returns the actual subscription price, state, and next assessment date.
- This flow enrolls each account **once per plan**, including after cancellation; self-service reactivation and re-enrollment are not supported. The Identity database stores only the write reservation. It reuses Maxio's `uniqueness_token` within the provider's documented retention window. If the result is still unknown after that window, the API fails closed with `409` rather than risking another subscription. Operators should reconcile with Maxio before releasing a reservation for another attempt.
- In-memory Identity data is lost on restart, including demo user IDs and reservations. Maxio records are not deleted. Use the existing SQL Server Identity database and apply the `AddSubscriptionEnrollments` migration for durable operation. Never expose the sample demo accounts in a live deployment.

Confirmed against the [official Maxio .NET SDK operation contracts](https://github.com/maxio-com/ab-dotnet-sdk/tree/main/doc/controllers), the [Maxio signup API](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/create-subscription), and the [Maxio retry contract](https://developers.maxio.com/http/getting-started/about-the-api/tips-and-best-practices).

