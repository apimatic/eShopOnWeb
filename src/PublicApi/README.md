# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscriptions

The subscriptions API is separate from basket checkout. Maxio is authoritative for billing terms and state. An enrollment is unique per shopper and product handle. A shopper can enroll in multiple plans, but cancellation, plan changes, and re-enrolling in a canceled plan are not supported by this API. Enrollments use invoice-based collection without accepting card data.

1. Use the .NET 10 SDK to compile the generated Maxio SDK; PublicApi itself targets .NET 8. The SDK project reference expects the bundled `maxio-advanced-billing` plugin under `../marketplace/plugins/` relative to the repository. If it is installed elsewhere, set the `MaxioSdkProject` environment variable or MSBuild property to the absolute path to the plugin's `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` before building. CI needs access to that SDK source too.
2. In Git Bash, load the sandbox values into PublicApi user-secrets (never into appsettings). `Maxio:BaseUrl` is optional; leave it unset for the normal sandbox. If set, it replaces the derived base URL and may include a path prefix. `MAXIO_ENVIRONMENT` is not a fifth application setting; Development verifies that the selected Maxio site is a test site before serving billing requests.

   ```bash
   dotnet user-secrets set --project src/PublicApi Maxio:ApiKey "$MAXIO_API_KEY"
   dotnet user-secrets set --project src/PublicApi Maxio:Subdomain "$MAXIO_SITE_SUBDOMAIN"
   dotnet user-secrets set --project src/PublicApi Maxio:ProductFamilyHandle "$MAXIO_DEFAULT_PRODUCT_FAMILY"
   dotnet dev-certs https --check --trust
   ```

3. Run only PublicApi for the subscription demo. Use the HTTPS URL in the `PublicApi` launch profile or bind explicitly to a port in your assigned block. Use an in-memory database and obtain a fresh bearer token after restarting the process:

   ```bash
   UseOnlyInMemoryDatabase=true DOTNET_ROLL_FORWARD=Major dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

4. In `/swagger`, call `POST /api/authenticate` with the Development demo shopper (`demouser@microsoft.com`, password `Pass@word1`). Authorize with `Bearer <token>`; the storefront cookie is not accepted. Call `GET /api/subscription-plans` and locate `eshop-pro` ($299.00/month) or `basic-plan` ($29.00/month). `isPartial: true` means the catalog is incomplete and new enrollments are blocked.
5. Call `POST /api/subscriptions` with `{"productHandle":"eshop-pro"}`. Expect `201` and billing details; replay returns `200` with the same subscription ID. A simultaneous request may return `202` while the subscription is being confirmed, or `409` while the shared customer is being created. Call `GET /api/my-subscriptions` to see the current subscription and its next billing attempt from Maxio. An unoffered handle returns `400` and a request without a bearer token returns `401`.

### Deployment and recovery

- Configure the same secret `Authentication:Jwt:SigningKey` (base64 of at least 32 random bytes) in PublicApi and Web if using the existing Web-to-API admin sign-in. PublicApi requires it outside Development/Testing; standalone Development uses an ephemeral per-process key when unset. Do not expose the Development sample accounts in production, and remove or reset them in any preexisting database that was seeded with sample credentials.
- Use the existing SQL Server catalog database shared by API replicas, apply the `AddBillingClaims` migration before serving requests, and retain its claims with database backups. The in-memory database loses both the claims and demo Identity IDs on restart; it is for local demos only. Rotate Maxio credentials through a process restart.
- A timeout or unusable response can occur after Maxio committed a write. The API checks the saved reference before confirming and periodically reconciles unresolved claims. An unresolved claim is never automatically released on a lookup miss. For a persistent pending claim, use the opaque reference logged by the API to reconcile with Maxio; release the claim only after confirming that no write occurred and cannot still complete. Do not delete claims to force a retry.

