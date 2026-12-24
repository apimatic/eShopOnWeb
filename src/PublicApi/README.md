# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi uses Maxio Advanced Billing independently of baskets and orders. The HTTP client follows `maxio-spec/maxio/openapi.yaml` and its referenced schemas. Configure `Maxio:ApiKey`, `Maxio:Subdomain` and `Maxio:ProductFamilyHandle` using PublicApi user-secrets in Development or a deployment secret provider. The fallback environment variables are `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN` and `MAXIO_DEFAULT_PRODUCT_FAMILY`, respectively. Optional `Maxio:BaseUrl` replaces the subdomain-derived base address (HTTPS, or loopback HTTP for testing); any base path is retained. Never commit credentials. Use only a sandbox site for development.

From the repository root (Git Bash):

```sh
DOTNET_ROLL_FORWARD=Major UseOnlyInMemoryDatabase=true dotnet run --project src/PublicApi --launch-profile PublicApi
```

In PublicApi Swagger (`/swagger` on the profile's HTTPS port):

1. `POST /api/authenticate` with the seeded demo credentials. In **Authorize**, enter `Bearer ` followed by the returned `token`. A storefront cookie is not sufficient.
2. `GET /api/subscription-plans` lists available, non-archived products in the configured family that don't require a card or an address. Prices are integer cents per indicated interval.
3. `POST /api/subscriptions` with `{"productHandle":"<handle from plans>"}`. The first enrollment returns **201**, and a repeat returns **200** with the same `subscription.id`. Check `plan`, `currency`, `state` and `nextBillingDate` on `subscription`. This creates a real sandbox subscription with **remittance** collection (invoice, no automatic card charge). It does not pay the invoice.
4. `GET /api/my-subscriptions` returns the current user's subscriptions directly from Maxio. Sign in as a different user and verify isolation.

Identity has no first/last names, so new Maxio customers use neutral labels and the account's email. The customer reference derives from the immutable Identity user ID, not the email. The in-memory database generates fresh user IDs on restart; use persistent Identity storage to preserve this association. Keep the reference namespace exclusive to this store on the configured site.

The signup check and creation are serialized per shopper (SQL Server application lock, or process-local gate for in-memory). Canceled, expired and failed-to-create subscriptions allow a new signup. A lost create response triggers a read, never a blind write retry. For **502/503**, check the account before retrying. A missing handle is **400**, an unavailable plan **404**, and a rejected signup **422**. `dotnet test tests/PublicApiIntegrationTests` uses an isolated HTTP handler, not sandbox credentials.

