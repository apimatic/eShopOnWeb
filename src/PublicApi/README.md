# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Recurring subscriptions

This is separate from basket checkout. Maxio Advanced Billing holds the catalog, customers and subscription state. The client implements the operations in `maxio-spec/maxio/openapi.yaml` and their referenced schemas. Use a **test site** with Relationship Invoicing: signup uses `payment_collection_method: remittance`, so Maxio invoices the balance instead of charging a card. An active subscription does not mean its invoice has been paid.

### Local setup (PowerShell, from the repository root)

Use development user-secrets, not tracked configuration files. `MAXIO_ENVIRONMENT` identifies the supplied environment; the API server comes from the site's subdomain, not a separate sandbox hostname. Confirm the credentials are for a sandbox before subscribing.

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi

$env:UseOnlyInMemoryDatabase = 'true'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

Leave `Maxio:BaseUrl` unset for the normal `https://{site}.chargify.com` server. If supplied, it replaces the whole base address, including any path prefix. Only use a trusted override: it receives the API key. Outside Development, supply the same `Maxio:` keys via a secure .NET configuration provider. Missing billing configuration does not prevent the storefront from starting.

### Verify in Swagger

1. Open `/swagger` on the PublicApi HTTPS address. POST `/api/authenticate` with the seeded shopper's `username` and `password` (see `AppIdentityDbContextSeed` and `AuthorizationConstants.DEFAULT_PASSWORD`). Paste `Bearer ` followed by the returned `token` into **Authorize**. The Web cookie is not sufficient.
2. GET `/api/subscription-plans`. Choose an available `handle` from `plans`. Prices are integer cents in the indicated currency, per `interval` and `intervalUnit`. Archived, card-required and handle-less products are not offered.
3. POST `/api/subscriptions` with `{"planHandle":"<selected handle>"}`. Optional `firstName` and `lastName` are used only for a new customer; they default to `eShop` and `Shopper` because Identity has no name fields. The API obtains the account ID and email from the authenticated account, never the request body.
4. Expect `201` on creation or `200` for an existing enrollment. Repeat the request: the subscription ID should stay the same. GET `/api/my-subscriptions` to check the plan, state and `nextBillingDate` (next assessment, falling back to current period end; nullable). An account without a customer returns an empty `subscriptions` list without writing to Maxio.

Customer references use the immutable Identity ID. The in-memory demo accounts have stable IDs; other in-memory accounts disappear on restart. Requests for the same account are serialized within a process. A deterministic subscription reference and reads of Maxio's customer subscriptions let retries recover from a lost response or a competing signup. Different plans are independent; canceled, expired and failed signups do not block a new enrollment. On a timeout, check `/api/my-subscriptions` before retrying. The integration never automatically retries a billing POST.

Run `dotnet test tests/PublicApiIntegrationTests` to exercise the API with a simulated Maxio transport and no sandbox writes.

