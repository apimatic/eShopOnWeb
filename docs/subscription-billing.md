# Subscription billing with Maxio

Recurring billing is separate from the storefront basket and checkout. Use **PublicApi** with a JWT from `/api/authenticate`. The storefront's sign-in cookie is not accepted. Maxio owns subscription price, state, and billing dates; the application database holds only write reservations and confirmed provider IDs for deduplication.

## Set up and verify the sandbox

1. Install the `maxio-advanced-billing` plugin and use the .NET 10 SDK to build its bundled source. By default the project reference resolves under `../marketplace/plugins/maxio-advanced-billing/sdk/dotnet/`, relative to the repository root. For a different installation, set `MaxioSdkProject` to the absolute path of the bundled `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` as an environment variable or MSBuild property. CI also needs that source; the generated SDK isn't a published NuGet dependency.
2. From the repository root, import the provided sandbox variables into PublicApi user secrets (PowerShell). The values are not stored in the repository:

   ```powershell
   @{
     'Maxio:ApiKey' = $env:MAXIO_API_KEY
     'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
     'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets --project src/PublicApi/PublicApi.csproj set
   ```

   `Maxio:BaseUrl` is optional. If supplied, the SDK uses it as the base URL instead of deriving the host from the subdomain. Set it only to a trusted endpoint. Use `MAXIO_ENVIRONMENT=sandbox` when verifying the sandbox; Development and the in-memory database also require Maxio to confirm that the site is a test site before billing proceeds. The default server region is US; `MAXIO_ENVIRONMENT=eu` selects the EU server node. `Maxio:BaseUrl` can override either node.
3. Check the development HTTPS certificate with `dotnet dev-certs https --check --trust`. Start PublicApi on your assigned port. In this workspace the `PublicApi` profile uses HTTPS port `56563`:

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:MAXIO_ENVIRONMENT = 'sandbox'
   # Only needed if the ASP.NET Core 8 runtime is unavailable:
   # $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi/PublicApi.csproj --launch-profile PublicApi
   ```

4. Open `https://localhost:56563/swagger`. Call `POST /api/authenticate` with the development demo shopper (`demouser@microsoft.com` and the repository's sample password). Copy the response's `token` into Swagger's **Authorize** dialog as `Bearer <token>`.
5. Call `GET /api/subscription-plans`. On the seeded sandbox it should show Pro at `29900` cents and Basic at `2900` cents, both USD monthly. Call `GET /api/my-subscriptions` for the signed-in shopper's current subscriptions.
6. Call `POST /api/subscriptions` with `{"productHandle":"eshop-pro"}`. Optional `firstName` and `lastName` are used only when a Maxio customer is first created; the email comes from the Identity account. A successful create returns `201` with the provider's subscription ID, plan, price, currency, state, and `nextBillingAt`. Replay returns `200` with the existing subscription. A concurrent or unconfirmed request can return `202` with `Retry-After`; use the account list to check for confirmation. A handle not in the current catalog returns `404` without enrolling. No payment details are collected.
7. Call `GET /api/my-subscriptions` again and compare the returned details. An authenticated different account must not see the enrollment. Stop the host when finished. In-memory mode loses both Identity data and write claims at restart, so reuse the same running host to verify replay.

## Deployment and recovery

- Put the three required `Maxio:` settings in your deployment secret/configuration store. If no Maxio settings are supplied, billing returns `503` to authenticated callers and the existing app remains usable. A partially configured integration fails startup. Restart the host to rotate the Maxio API key. Billing does not send request bodies, credentials, or customer references to logs.
- Use the existing SQL Server Catalog and Identity databases for durable operation. Apply the `AddBillingWriteClaims` Catalog migration before serving traffic. Configure `PublicApi:JwtSigningKey` (`PublicApi__JwtSigningKey` in the environment) with a securely generated key of at least 32 bytes outside Development. PublicApi validates issuer and audience with that signing key; obtain a new JWT after enabling it. Do not deploy the sample credentials: remove or rotate any demo accounts already present, and do not seed them from a companion Web instance.
- Enrollment is one subscription per shopper and offered plan, including replays after cancellation. Cancellation, re-enrollment, payment collection, and metered usage are outside this API. `nextBillingAt` is nullable when Maxio has no next assessment scheduled.
- A background worker re-reads Maxio for unresolved writes. If Maxio never confirms a write, the reservation intentionally stays blocked rather than risk duplicate billing. For an aged reservation, have an operator verify the exact reference in Maxio and investigate logs before changing the database. Never release a reservation based on a transient lookup miss alone.

Run `dotnet build eShopOnWeb.sln` and `dotnet test eShopOnWeb.sln`. For the tests, unset `ASPNETCORE_URLS` so the assigned launch URLs do not change TestServer's redirect behavior; no Maxio sandbox calls are needed by the automated tests.
