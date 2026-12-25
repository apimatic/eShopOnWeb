# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify Maxio subscription billing

Subscription billing runs alongside Catalog → Basket → Order. It is exposed on PublicApi, not on the cookie-authenticated storefront. The outbound contract is [`maxio-spec/maxio/openapi.yaml`](../../maxio-spec/maxio/openapi.yaml).

1. From the repo root in Bash, load your **sandbox** settings into PublicApi's user-secrets (already done in the provisioned workspace):

   ```bash
   dotnet user-secrets set 'Maxio:ApiKey' "$MAXIO_API_KEY" --project src/PublicApi >/dev/null
   dotnet user-secrets set 'Maxio:Subdomain' "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi >/dev/null
   dotnet user-secrets set 'Maxio:ProductFamilyHandle' "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi >/dev/null
   ```

   `Maxio:BaseUrl` is optional. When set, it replaces `https://{Subdomain}.chargify.com`, including any configured path prefix. `MAXIO_ENVIRONMENT` identifies the provisioned environment; whether the target is a test site is a property of the Maxio site, not a change to the default hostname template. For a different sandbox, verify `site.test` from Maxio's `GET /site.json` before creating subscriptions.

2. Check the HTTPS dev cert and launch on a port in your assigned block:

   ```bash
   dotnet dev-certs https --check --trust
   ASPNETCORE_ENVIRONMENT=Development UseOnlyInMemoryDatabase=true DOTNET_ROLL_FORWARD=Major \
     dotnet run --no-launch-profile --project src/PublicApi -- --urls "https://localhost:$APP_PORT_BLOCK_BASE"
   ```

3. Open `https://localhost:<port>/swagger`. Call `POST /api/authenticate` with the seeded development shopper `demouser@microsoft.com` and password `Pass@word1`. In Swagger's **Authorize** dialog enter `Bearer <token>` from the response. Requests without a bearer token return `401`.
4. Call `GET /api/subscription-plans`. The sandbox includes `eshop-pro` at `29900` and `basic-plan` at `2900`, in cents per month. The API lists eligible plans from the configured family, not a fixed set of handles or IDs.
5. Call `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}`. Expect `201` with the subscription ID, plan, recurring price and currency, state, and next scheduled billing date. With the same token and plan, repeat the POST: expect `200` and the same ID. If a concurrent request is still resolving, expect `202` and repeat after a short wait. `GET /api/my-subscriptions` should show one matching subscription. Signing in as a different user must not show it.

### Deployment and recovery

- Configure these settings via a secret provider or `Maxio__ApiKey`, `Maxio__Subdomain`, `Maxio__ProductFamilyHandle`, `Maxio__BaseUrl`. Use a supported HTTPS base address; HTTP is allowed only for loopback test doubles. Signup uses Maxio remittance (invoice/manual payment) and does not collect payment details.
- With Maxio enabled, set a private, randomly generated `Authentication:JwtSigningKey` (at least 32 UTF-8 bytes) outside Development. Share it across PublicApi instances and with Web if Web also issues JWTs for PublicApi; do not share it with unrelated deployments. Development can fall back to an ephemeral signing key when Maxio is configured. Do not expose the reference app's sample accounts or passwords in a live deployment.
- Apply the **Identity** migration `CreateSubscriptionSignupIntents` to the shared Identity SQL database. PublicApi's existing Identity startup path applies migrations automatically when using SQL Server. The table stores only the claim to send a signup request; Maxio holds the subscription and supplies all billing data. In-memory mode loses both reservations and seeded Identity user IDs at restart; it is for local testing only.
- Signup is idempotent per Identity user and plan within the configured family. On an ambiguous provider response, the API retains the reservation and looks up the subscription by reference instead of issuing another create. If `202` persists, investigate the reservation in `SubscriptionSignupIntents` and the matching reference in Maxio. Do not remove the reservation unless the provider confirms the original create did not and cannot complete. A lookup miss alone does not prove that.

Run the automated suite with `UseOnlyInMemoryDatabase=true DOTNET_ROLL_FORWARD=Major dotnet test eShopOnWeb.sln`. The subscription tests simulate Maxio responses and do not use sandbox credentials.

