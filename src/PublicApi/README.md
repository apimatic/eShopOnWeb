# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing with Maxio Advanced Billing

Subscription billing runs alongside the existing catalog, basket, and order flow. The JWT-authenticated endpoints are:

| Method and path | Result |
|---|---|
| `GET /api/subscription-plans` | Plans in the configured Maxio product family that support signup without collecting a card or address. Prices are in cents in the site's primary currency. |
| `POST /api/subscriptions` | Enrolls the signed-in shopper by `planHandle`. Returns `201` for a newly confirmed enrollment or `200` for a replay. Both include the Maxio subscription ID, plan, recurring price in cents, currency, state, and next regular billing date. |
| `GET /api/my-subscriptions` | The signed-in shopper's current subscription data from Maxio. Returns an empty list if the shopper has no Maxio customer. |

No payment details are collected. Maxio creates invoices using the site's invoicing architecture (`remittance` for Relationship Invoicing, `invoice` for legacy sites). The billing contact email comes from the signed-in user's Identity record. `firstName` and `lastName` are optional on signup and used only when creating the Maxio customer; they default to `eShop` and `Shopper` because the reference app doesn't store names.

### Verify against the sandbox

1. Load the sandbox values into local .NET user-secrets (Git Bash, from the repository root). Leave `Maxio:BaseUrl` unset to use the spec's `https://{site}.chargify.com` template. If set, `Maxio:BaseUrl` replaces that base and may include a path prefix.

   ```bash
   dotnet user-secrets set --project src/PublicApi 'Maxio:ApiKey' "$MAXIO_API_KEY"
   dotnet user-secrets set --project src/PublicApi 'Maxio:Subdomain' "$MAXIO_SITE_SUBDOMAIN"
   dotnet user-secrets set --project src/PublicApi 'Maxio:ProductFamilyHandle' "$MAXIO_DEFAULT_PRODUCT_FAMILY"
   ```

2. Verify the HTTPS development certificate, then run PublicApi. Use the HTTPS URL reported by the `PublicApi` launch profile (not the Web host).

   ```bash
   dotnet dev-certs https --check --trust
   DOTNET_ROLL_FORWARD=Major UseOnlyInMemoryDatabase=true dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. Open `/swagger` on that URL. Call `POST /api/authenticate` as the demo shopper (`demouser@microsoft.com` / `Pass@word1`), then click **Authorize** and enter `Bearer ` followed by the returned `token`.
4. Call `GET /api/subscription-plans`. The seeded sandbox includes `eshop-pro` (29,900 USD cents/month) and `basic-plan` (2,900 USD cents/month).
5. Send `{"planHandle":"eshop-pro"}` to `POST /api/subscriptions`. Expect `201`, state `active`, and a `nextBillingAt` timestamp. Send the same request again: expect `200` and the same subscription ID. Call `GET /api/my-subscriptions`; the ID should appear once. You can repeat with `basic-plan` to verify enrollment in a second plan.
6. Stop PublicApi when finished. In-memory Identity data (including seeded user IDs and write reservations) is recreated on restart. Maxio sandbox records remain; this mode is for local demos, not persistence testing or production.

Run the offline HTTP integration tests with `dotnet test tests/PublicApiIntegrationTests --filter FullyQualifiedName~SubscriptionEndpoints`.

### Deployment and recovery

- Store the `Maxio` settings in the deployment's secret/configuration provider. In non-Development environments billing fails closed unless `Jwt:SigningKey` is set to a non-demo key of at least 32 bytes and `Identity:SeedDemoUsers` is `false`. Supply the same high-entropy signing key to both hosts if they issue tokens for PublicApi. Disable demo seeding on both hosts and remove or reset previously seeded demo accounts before exposing either host. Tokens issued before the immutable user ID was added must be refreshed for account and enrollment endpoints.
- Use the existing SQL Server Identity database and apply the `AppIdentityDbContext` migration `AddBillingEnrollments` (it is included in the existing startup migration path). All PublicApi replicas must share this database. The table is a write guard, not a local copy of subscription state.
- Maxio guarantees unique customer references but the spec does not guarantee idempotent subscription creation. eShop allows one enrollment per user, site and plan; a canceled subscription is not automatically recreated. Once eShop reserves an enrollment, it never automatically re-sends the create call. It uses the Maxio subscription reference to reconcile retries. If confirmation is still pending, the API returns `503` rather than risking a second invoice. For an unresolved reservation, an operator should use its `SubscriptionReference` in Maxio and inspect the signup outcome. Remove the reservation only after confirming that no enrollment was created and no create is in flight; then the same request can safely be submitted again.

