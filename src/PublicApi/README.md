# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscription billing

Subscriptions are separate from the basket and order flow. Maxio owns the catalog, subscriptions, and billing schedule. These endpoints enroll shoppers in cardless plans using manual invoice/remittance collection; they do not collect card details, change an existing plan, or record metered usage.

### Verify against the sandbox

1. In Bash, load the provisioned sandbox settings into PublicApi's user-secrets (not the Web project's). `MAXIO_ENVIRONMENT` identifies the provisioned environment; the default US server is `https://{subdomain}.chargify.com`. For another region or an HTTP test double, use `Maxio:BaseUrl` to override that address, including any path prefix. Use HTTPS for real Maxio credentials.

   ```bash
   dotnet user-secrets set 'Maxio:ApiKey' "$MAXIO_API_KEY" --project src/PublicApi
   dotnet user-secrets set 'Maxio:Subdomain' "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
   dotnet user-secrets set 'Maxio:ProductFamilyHandle' "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
   # Optional: dotnet user-secrets set 'Maxio:BaseUrl' "$MAXIO_BASE_URL" --project src/PublicApi
   ```

2. Check `dotnet dev-certs https --check --trust`, then run `UseOnlyInMemoryDatabase=true DOTNET_ROLL_FORWARD=Major dotnet run --project src/PublicApi --launch-profile PublicApi`. Open `/swagger` on the HTTPS URL printed by PublicApi. Use the profile in your assigned port block; the Web host and its login cookie are not needed.
3. In Swagger, call `POST /api/authenticate` as `demouser@microsoft.com` with the [seeded demo password](../ApplicationCore/Constants/AuthorizationConstants.cs). Copy the returned `token` and click **Authorize**, entering `Bearer <token>`.
4. Call `GET /api/subscription-plans`. In the seeded sandbox, `eshop-pro` is `29900` cents and `basic-plan` is `2900` cents, both monthly in USD. The endpoint lists non-archived products with a handle that do not require a payment profile, from the configured family.
5. Call `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}`. Expect `201` with the Maxio subscription ID, plan, recurring price, state, and next billing timestamp. Repeat the same POST: expect `200` with the same ID. Call `GET /api/my-subscriptions` to see the current state from Maxio. You can also enroll in `basic-plan` with the same JWT.

To run the automated suite without contacting Maxio, use `env -u ASPNETCORE_URLS UseOnlyInMemoryDatabase=true DOTNET_ROLL_FORWARD=Major dotnet test Everything.sln` from the repo root. Clearing the service launch URL keeps HTTPS redirection from interfering with the in-process test hosts.

### Signup and operations

- The JWT's stable Identity user ID determines the Maxio customer reference. The body accepts only a plan handle; it cannot select someone else's customer or set a price. The account endpoint reads Maxio on every call. Subscription prices come from the subscription, not the latest plan price; `nextBillingAt` is Maxio's `next_assessment_at` (which can be a retry time) and may be null.
- One signup per identity user and plan handle per Maxio site is supported, even after cancellation. A primary-key reservation in the existing Identity database prevents duplicate POSTs across replicas sharing that database. An existing signup is recovered from the customer's Maxio subscriptions. If the reservation exists but no matching subscription is visible, the API returns `409` instead of blindly sending another potentially billable request. If that persists, operations must verify the original outcome in Maxio before clearing the reservation; an immediate lookup miss after a timeout is not proof it failed. The application logs the reservation key and Maxio subscription reference when a reserved write returns an error.
- In-memory mode is for the sandbox only: restarting drops signup reservations and recreates the demo users with new IDs. Use the existing SQL Server Identity database and its migrations for durable signup protection. Share that database across PublicApi replicas of the same deployment. In non-Development environments, subscription routes also require a private `Jwt:SigningKey` (at least 32 UTF-8 bytes, provisioned through secrets); configure the same key on Web if it issues tokens for this PublicApi. Do not deploy the sample seeded credentials.

