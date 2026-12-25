# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscriptions

This API is separate from the storefront basket and checkout. All three routes require a PublicApi bearer token, not a storefront session cookie.

| Method and route | Behavior |
| --- | --- |
| `GET /api/subscription-plans` | Lists active, cardless plans in the configured Maxio family, with price in cents, site currency, and billing interval. |
| `POST /api/subscriptions` | Accepts `{"productHandle":"<handle>"}`. Returns `201` on first enrollment or `200` with the same subscription on replay. Optional `firstName` and `lastName` apply only when creating the Maxio customer; otherwise the demo label **eShop Shopper** is used. Customer ID and email are never taken from the request. |
| `GET /api/my-subscriptions` | Reads the caller's subscriptions directly from Maxio; returns `[]` if the caller has no Maxio customer. Each subscription shows the enrolled price in cents, currency, state, and Maxio's next assessment date (nullable). |

### Verify with the sandbox

1. From the repository root in Git Bash, load the supplied environment variables into **PublicApi** user-secrets. This keeps the values outside the repository. `MAXIO_ENVIRONMENT` selects the spec region (`US` by default or `EU`), not test versus live. Use credentials for a Maxio **test site**; Development rejects enrollment on live sites.

   ```bash
   dotnet user-secrets set --project src/PublicApi "Maxio:ApiKey" "$MAXIO_API_KEY" >/dev/null
   dotnet user-secrets set --project src/PublicApi "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" >/dev/null
   dotnet user-secrets set --project src/PublicApi "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" >/dev/null
   ```

   If needed, set `Maxio:BaseUrl` to an absolute API base URL. This replaces the derived address completely, including any path prefix; use HTTPS outside local testing. The integration uses the checked-in [Maxio OpenAPI spec](../../maxio-spec/maxio/openapi.yaml).

2. Check `dotnet dev-certs https --check --trust`, then start PublicApi on its assigned ports (stop any previous instance first):

   ```bash
   UseOnlyInMemoryDatabase=true DOTNET_ROLL_FORWARD=Major dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. Open `/swagger` on the HTTPS address shown by PublicApi. Execute `POST /api/authenticate` with `{"username":"demouser@microsoft.com","password":"Pass@word1"}`. Copy the response `token`, then use Swagger's **Authorize** button to enter `Bearer <token>`.
4. Execute `GET /api/subscription-plans`. Copy a `productHandle` into `POST /api/subscriptions` and submit. Verify the plan, price, active state, and next billing date. Submit the same request again and verify it returns `200` and the same subscription `id`.
5. Execute `GET /api/my-subscriptions` and verify the same `id` appears once. To verify isolation, authenticate as `admin@microsoft.com` with the same demo password and replace the bearer token; the shopper's subscription must not be listed. Stop PublicApi when finished.

### Deployment and retry behavior

- Maxio owns customers, subscriptions, invoices, and renewal state. This integration enrolls without a payment profile by using manual invoicing (`remittance` for Relationship Invoicing, `invoice` for legacy Statements). Enrollment is not confirmation that payment was collected.
- Outside Development, configure a private, Base64-encoded `Jwt:SigningKey` of at least 32 random bytes (for example via `Jwt__SigningKey`) when enabling billing. Share the key across PublicApi instances and with Web if using its admin tokens. Development generates an ephemeral API key for signing JWTs if none is configured; authenticate again after restarting. Seeded demo users cannot enroll outside Development.
- Use the existing persistent Identity SQL database in deployment; apply the Identity migration for `SubscriptionEnrollments` before serving traffic. The local reservation prevents a second Maxio subscription write for the same account and plan, even across API replicas. This guarantee for ambiguous writes requires persistent storage. With EF InMemory, the reservation and seeded user IDs disappear on restart, but sandbox billing records remain in Maxio.
- A retry checks Maxio first. If the original write could have succeeded but no matching subscription is visible yet, the API returns `503` rather than issuing another write. Operators can locate a reservation by Maxio site and customer IDs in `SubscriptionEnrollments`, then reconcile its `Reference` against that customer's subscriptions in Maxio. Clear the reservation only after confirming that the original write did not commit and is no longer in flight. The same account and product handle represent one enrollment; this flow does not recreate canceled subscriptions or implement plan changes.

