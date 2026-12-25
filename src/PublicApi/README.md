# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Subscriptions are separate from the catalog basket and order checkout. Maxio owns the
product catalog, billing customers, and subscription state. The API offers recurring plans
from the configured product family that can be purchased without collecting a card or
billing/shipping address. Signups use remittance (invoice billing, not automatic card charges).

### Run and verify in the sandbox

1. In Git Bash, import the provided environment variables into PublicApi's .NET user
   secrets. Redirect command output so the secret values aren't printed. Do not put
   credentials into `appsettings` or the launch profile.

   ```bash
   dotnet user-secrets set 'Maxio:ApiKey' "$MAXIO_API_KEY" --project src/PublicApi >/dev/null
   dotnet user-secrets set 'Maxio:Subdomain' "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi >/dev/null
   dotnet user-secrets set 'Maxio:ProductFamilyHandle' "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi >/dev/null
   ```

   `Maxio:BaseUrl` is optional and replaces `https://{subdomain}.chargify.com` when set.
   A path prefix in the override is retained. Development writes require Maxio to report
   that the site is in test mode; `MAXIO_ENVIRONMENT` is not a substitute for that check.
2. From the repository root, run:

   ```bash
   dotnet dev-certs https --check --trust
   dotnet build eShopOnWeb.sln
   UseOnlyInMemoryDatabase=true dotnet run --project src/PublicApi --launch-profile PublicApi --no-build
   ```

   Use the assigned HTTPS address printed by PublicApi. If only a newer ASP.NET Core
   runtime is installed, export `DOTNET_ROLL_FORWARD=Major` first.
3. Open `/swagger` on PublicApi. Run `POST /api/authenticate` with the local demo account
   (`demouser@microsoft.com` / `Pass@word1`), then select **Authorize** and enter `Bearer `
   followed by the returned token. The Web storefront cookie does not authorize these endpoints.
4. Run `GET /api/subscription-plans`. The seeded sandbox offers `basic-plan` at 2,900 USD
   cents per month and `eshop-pro` at 29,900 USD cents per month.
5. Run `POST /api/subscriptions` with `{"planHandle":"eshop-pro","firstName":"Sandbox","lastName":"Shopper"}`.
   Names are required only when creating the Maxio customer; the email comes from the
   authenticated account. A successful response shows the plan, recurring price, currency,
   Maxio state, and next billing date. If Maxio is still creating it, the API returns `202`
   with the pending subscription and a link to the account endpoint.
6. Submit the same plan again (or send both requests concurrently). The same subscription
   ID is returned. `GET /api/my-subscriptions` lists the enrollment; a different shopper
   does not see it. With the in-memory Identity store, do these checks before restarting:
   the demo users receive new local IDs on restart, although the Maxio records remain.

### Retry and deployment behavior

Customer references are derived from the immutable eShop identity ID, not email or
caller-supplied IDs. Each Maxio customer/plan handle pair gets one subscription reference.
Replays (including after a timeout) look up the same reference, and duplicate-create
responses are reconciled with Maxio. Replaying a canceled enrollment returns its current
state; it does not start a new subscription. A different plan handle is a separate signup.
No local billing mapping or migration is needed. Use a persistent Identity store for real
accounts, and don't share a Maxio site across environments that reuse Identity IDs.

Outside Development, configure a private, randomly generated `Jwt:SigningKey` (at least
32 bytes) and `SeedDemoUsers=false` before enabling Maxio. Use the same signing key on Web
if it also issues PublicApi bearer tokens, and disable demo seeding there as well. Disabling
seeding does not remove existing demo accounts; remove or disable those before deployment.
Existing bearer tokens without an Identity ID must be refreshed by signing in again.

The wire client follows the provided OpenAPI specification at
`maxio-spec/maxio/openapi.yaml`. `dotnet test tests/PublicApiIntegrationTests` runs the
subscription endpoint tests with a fake Maxio transport; it doesn't contact a billing site.

