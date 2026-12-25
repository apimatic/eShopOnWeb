# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify subscription billing

1. Use the .NET 10 SDK (the Maxio plugin SDK requires it); the app still targets .NET 8. The build uses the plugin’s SDK source in place. If your plugin isn't in the sibling `marketplace` directory, set the `MaxioSdkProject` environment variable to the absolute path of its `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` before building. CI must provision the same SDK source. Trust the HTTPS development certificate (`dotnet dev-certs https --trust`).
2. Load the **sandbox** credentials into PublicApi user-secrets from Git Bash. Do not enable shell tracing. The optional `Maxio:BaseUrl` selects an explicit base address (e.g. a gateway) without deriving it from the subdomain. Leave it unset for the sandbox.

   ```bash
   dotnet user-secrets set 'Maxio:ApiKey' "$MAXIO_API_KEY" --project src/PublicApi
   dotnet user-secrets set 'Maxio:Subdomain' "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
   dotnet user-secrets set 'Maxio:ProductFamilyHandle' "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
   ```

3. Start the PublicApi only. Set `DOTNET_ROLL_FORWARD=Major` if the ASP.NET Core 8 runtime is not installed. On this clone use the assigned ports in `launchSettings.json`:

   ```bash
   UseOnlyInMemoryDatabase=true dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

4. Open `/swagger` on the PublicApi HTTPS address printed at startup. Call `POST /api/authenticate` with the development shopper `demouser@microsoft.com` and the seeded demo password `Pass@word1`. In Swagger, authorize using `Bearer <token>` (or set the `Authorization` header in your HTTP client). The storefront cookie is not accepted by these endpoints.
5. Call `GET /api/subscription-plans`. The seeded family includes `eshop-pro` (USD 299.00/month) and `basic-plan` (USD 29.00/month). Call `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}`. No card, customer ID, or amount is supplied. Call `GET /api/my-subscriptions` and confirm the subscription ID, plan, price, state and next billing date. Repeat the POST: it returns the same subscription, not a second enrollment. A confirmed new enrollment returns `201`, and a confirmed replay returns `200`. If you get `202` with `status: pending`, check the account collection in `Location` after `Retry-After`. If the status is `customerPending`, this request has not dispatched an enrollment: repeat the same POST after `Retry-After` to continue once the customer is confirmed.
6. Stop the process when done. In-memory databases reset on restart (including demo Identity IDs); use a persistent database when verifying durable claims across restarts.

### Deployment and behavior

- PublicApi validates `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle` at startup. Supply these through a deployment secret/configuration provider, not appsettings. `Maxio:BaseUrl` is optional (HTTPS, or HTTP for a loopback stub). Restart PublicApi after rotating the API key. Development writes require Maxio to identify itself as the configured test site.
- Outside Development, PublicApi requires `Authentication:JwtSigningKey` (environment form `Authentication__JwtSigningKey`), a randomly generated, deployment-managed secret of at least 32 bytes. Any other host that issues tokens for this API must use the same signing key. Sign in again if your token predates the stable user-ID claim.
- Deploy the `AddBillingClaims` migration in the existing SQL Server catalog database before serving billing traffic. Replicas must share catalog and identity databases. One shopper can enroll once per plan handle. Maxio stays authoritative for prices, renewal dates and state; the application stores only claims and provider IDs. Billing does not change the Web storefront or its basket/order flow.
- A possibly dispatched write is never automatically resent. PublicApi looks it up by its original reference and its background worker reconciles unresolved claims. If it remains unresolved, investigate the saved reference against Maxio before clearing a claim; a lookup miss alone is not proof that a write did not occur.

