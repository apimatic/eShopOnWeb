# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscription billing

The subscription endpoints run alongside the existing storefront checkout. Maxio Advanced Billing owns the plans, invoices, and subscription state. This is an **invoice-based** flow (`remittance` in Maxio): it does not collect a card or automatically charge one. The configured product family supplies the catalog; archived products and products that require a card are not offered.

### Configure and run against the sandbox

From the repository root, with the sandbox environment variables set, load credentials into the PublicApi user-secrets store (Git Bash syntax):

```bash
dotnet user-secrets set 'Maxio:ApiKey' "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set 'Maxio:Subdomain' "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set 'Maxio:ProductFamilyHandle' "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

The OpenAPI server template is `https://{site}.chargify.com`. Set `Maxio:BaseUrl` only to override that address, for example with a local contract-test server; its path prefix is preserved. In `Development`, the API checks Maxio's `site.test` before proceeding with billing. Use only a sandbox for testing.

```bash
dotnet dev-certs https --check --trust
UseOnlyInMemoryDatabase=true DOTNET_ROLL_FORWARD=Major dotnet run --project src/PublicApi --launch-profile PublicApi
```

Open `https://localhost:56703/swagger` (or the HTTPS URL printed by the API, within your assigned port block). In Swagger:

1. Call `POST /api/authenticate` with `{"username":"demouser@microsoft.com","password":"Pass@word1"}`. This is the built-in **development-only** shopper example. Copy the returned token and use **Authorize** with `Bearer <token>`. The Web storefront cookie does not authenticate PublicApi calls.
2. Call `GET /api/subscription-plans`. In the seeded sandbox, `eshop-pro` is 29900 USD cents per month, and `basic-plan` is 2900 USD cents per month.
3. Send `{"planHandle":"eshop-pro"}` to `POST /api/subscriptions`. A new enrollment returns `201` with its Maxio ID, plan, recurring price in cents, currency, state, and next billing date (Maxio's next assessment). Repeat the request: it returns `200` with the same subscription. A concurrent request may receive `409` while the first is unresolved; repeat it to look up the existing enrollment.
4. Call `GET /api/my-subscriptions`. It lists only subscriptions for the signed-in shopper, read directly from Maxio. To verify the alternate plan, repeat step 3 with `basic-plan` and check that the account shows both.

Automated tests (no live credentials needed): `dotnet test tests/PublicApiIntegrationTests --filter FullyQualifiedName~SubscriptionEndpointTests`.

### Deployment and recovery

- Use a private, randomly generated `Authentication:JwtSigningKey` (at least 32 bytes, unique to this deployment) outside Development. Billing is unavailable outside Development when only the public sample signing key is present. Do not expose the reference app's seeded demo/admin credentials in a real deployment. Use a shared, durable Identity database across PublicApi replicas, with the included `AddSubscriptionEnrollments` migration applied. The in-memory database is for a single demo process; a restart resets both the guard and the seeded Identity user IDs, so a freshly seeded demo account will not see subscriptions from a previous run.
- A customer is keyed by the immutable Identity user ID, not their email. The API allows one enrollment per Identity user and plan handle: replay returns the existing subscription, including its current state. To offer re-enrollment after cancellation, add a separate business flow rather than changing the retry behavior.
- The database only guards enrollment writes. If Maxio times out or returns an ambiguous result, the API retains the guard and checks Maxio on replay; it does not blindly create again. If a pending enrollment never appears, an operator should reconcile in Maxio before clearing a guard, and clear it only after verifying that no subscription was created and no request is still in flight. The Maxio customer reference is `eshop-user-<Identity user ID>`. The enrollment reference is `eshop-sub-` followed by the uppercase SHA-256 hex digest of the customer reference, a newline, and the plan handle (UTF-8). The guard key is the uppercase SHA-256 hex digest of the Maxio site ID, a newline, and that enrollment reference (UTF-8).

