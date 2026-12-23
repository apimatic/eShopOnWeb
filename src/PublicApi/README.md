# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Recurring subscriptions

PublicApi uses Maxio Advanced Billing for catalog prices, customer records and current subscription state. The basket, orders and checkout do not participate. All three routes require a bearer token from `POST /api/authenticate`. Sign in again after upgrading so the token includes the Identity user ID.

| Method and path | Behavior |
| --- | --- |
| `GET /api/subscription-plans` | Lists available products in the configured family, excluding archived products, products without handles and products requiring cards. Prices are integer cents per billing interval. |
| `POST /api/subscriptions` | Accepts only `{"productHandle":"<handle from plans>"}`. Returns 201 for a new subscription or 200 for an existing enrollment on the same plan. Other plans can be subscribed to separately. |
| `GET /api/my-subscriptions` | Returns current and historical subscriptions in this family for the authenticated customer, or an empty list before signup. |

The app looks up customers by a reference derived from the Identity ID. It uses the account email and the placeholder name “eShop Shopper” because the Identity profile lacks name fields. The two seeded in-memory users have stable IDs so restarting PublicApi preserves their connection to Maxio. This does not persist other in-memory data.

Enrollment uses **remittance**. Maxio invoices renewals without charging a stored card. The subscription's recorded price takes precedence over the catalog price. `nextBillingDate` is Maxio's `next_assessment_at`, which can be null or reflect a payment retry.

Concurrent requests for one customer are serialized locally. Deterministic Maxio uniqueness tokens protect customer and subscription writes across instances for 60 minutes. Later requests check the customer's subscriptions. Canceled, expired and failed signups allow a fresh enrollment. A duplicate response alone never confirms success. On 409, 502 or 503, check the account before retrying. A 422 indicates a rejected enrollment.

### Local sandbox

Run from the repository root in PowerShell. The PublicApi development host reads user-secrets. To provision a new machine with the sandbox environment variables already set, pipe the settings into the secret store.

```powershell
@{
    'Maxio:ApiKey' = $env:MAXIO_API_KEY
    'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
    'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
```

The same environment variables are fallbacks when the corresponding `Maxio` settings are absent. An optional `Maxio:BaseUrl` overrides subdomain resolution and preserves path prefixes. Use a trusted HTTPS endpoint. HTTP is allowed only on loopback for local tests. Keep the sample login and the reference app's built-in JWT signing key confined to development.

1. Set `$env:DOTNET_ROLL_FORWARD='Major'` and `$env:UseOnlyInMemoryDatabase='true'`, then run `dotnet run --project src/PublicApi --launch-profile PublicApi`.
2. In the PublicApi HTTPS Swagger UI, call `POST /api/authenticate` with `{"username":"demouser@microsoft.com","password":"Pass@word1"}`. In **Authorize**, enter `Bearer ` followed by the returned token.
3. List plans and copy a handle into the POST body. Submit twice and confirm both responses have the same subscription ID.
4. List your subscriptions and compare the plan, price, currency, state and next billing date. This creates a real sandbox enrollment if one does not already exist.

For isolated tests run `dotnet test tests/PublicApiIntegrationTests`. The subscription tests replace the outbound HTTP handler and use a synthetic catalog.

### Maxio Billing API references

[Authentication](https://ahshaikh.mintlify.app/introduction/authentication) · [Family products](https://ahshaikh.mintlify.app/api-reference/product-families/list-products-for-product-family) · [Customer lookup](https://ahshaikh.mintlify.app/api-reference/customers/read-customer-by-reference) · [Create customer](https://ahshaikh.mintlify.app/api-reference/customers/create-customer) · [Create subscription](https://ahshaikh.mintlify.app/api-reference/subscriptions/create-subscription) · [Payment methods](https://ahshaikh.mintlify.app/core-concepts/subscription-signup#payment-methods) · [Customer subscriptions](https://ahshaikh.mintlify.app/api-reference/customers/list-customer-subscriptions) · [Duplicate prevention](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention)

