# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

The PublicApi endpoints are separate from Basket and Order. Maxio owns the plan catalog,
subscription price, status and billing schedule. Signup supports cardless recurring products only;
it uses the site's invoice/remittance collection mode and does not collect a payment method.

### Local sandbox verification

1. Install the `maxio-advanced-billing` plugin and .NET 10 SDK. The bundled SDK is a project reference,
   not a NuGet package; by default this clone looks in the adjacent `marketplace/plugins` directory.
   For any other checkout or CI, set the `MaxioSdkRoot` environment or MSBuild property to the
   plugin's `sdk/dotnet` directory before building. Build with `dotnet build eShopOnWeb.sln`.
2. In Git Bash, import the three provisioned values via stdin (Python 3). Do not run with shell tracing.
   `MAXIO_ENVIRONMENT` is provisioning metadata, not an application setting. In Development the API
   verifies Maxio reports a sandbox site before it offers plans or creates anything.

   ```bash
   python -c 'import json,os; print(json.dumps({"Maxio:ApiKey":os.environ["MAXIO_API_KEY"],"Maxio:Subdomain":os.environ["MAXIO_SITE_SUBDOMAIN"],"Maxio:ProductFamilyHandle":os.environ["MAXIO_DEFAULT_PRODUCT_FAMILY"]}))' |
     dotnet user-secrets set --project src/PublicApi
   dotnet dev-certs https --check --trust
   UseOnlyInMemoryDatabase=true ASPNETCORE_ENVIRONMENT=Development \
     dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

   On a machine without the .NET 8 ASP.NET Core runtime, set `DOTNET_ROLL_FORWARD=Major` or install the
   runtime. Ensure the profile's ports are assigned to you; otherwise use `--no-launch-profile --urls
   https://localhost:<assigned-port>`.
3. Open `/swagger` on the PublicApi HTTPS URL. Call `POST /api/authenticate` with the development
   demo shopper (`demouser@microsoft.com`, `Pass@word1`), then click **Authorize** and enter
   `Bearer <token>` from the response. A Web cookie is not a PublicApi bearer token.
4. Call `GET /api/subscription-plans` and choose a returned `planHandle`. Call `POST /api/subscriptions`
   with `{"planHandle":"<returned-handle>"}`. First and last name are optional; email comes from the
   signed-in account. Expect `201` for a new enrollment, `200` with the same ID when reposting, or
   `202` with an operation phase for in-progress/unknown results. For `202`, wait for `Retry-After`
   and check the account; a repeat of the same POST can confirm it or continue after customer recovery.
5. Call `GET /api/my-subscriptions`. Check the plan, price in cents/currency, state, and `nextBillingAt`
   against the POST. An authenticated second shopper should not see the first shopper's subscription.
   Stop PublicApi when finished.

Run the isolated SDK-transport tests with `dotnet test tests/PublicApiIntegrationTests --filter
FullyQualifiedName~SubscriptionBillingTests` (single line). These tests do not call the sandbox.

### Deployment notes

- Supply `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle` via protected configuration.
  Optional `Maxio:BaseUrl` replaces the SDK base URL verbatim; use it for an approved proxy, stub or
  other Maxio region. The site response must still match `Maxio:Subdomain`. Restart after rotation.
- Configure `Jwt:SubscriptionSigningKey` as a high-entropy, base64-encoded 32–64 byte secret shared
  by PublicApi replicas. An ephemeral key is permitted only in Development/Testing. Legacy catalog
  tokens are not accepted by billing; authenticate with PublicApi. Do not deploy demo accounts or
  sample passwords, including any already seeded by the storefront.
- Apply the billing claim migration in the existing SQL Server catalog database. Use that shared DB
  with all replicas; in-memory mode is for a single-process demo and loses identity and claim state
  on restart. Do not replay an ambiguous in-memory signup after a restart. A confirmed or ambiguous
  claim blocks a second write for the same shopper and plan, including terminal subscriptions.
- An uncertain provider write is re-read, never blindly retried. The background worker only reads
  Maxio. Monitor repeated unresolved-claim warnings and verify the outcome at Maxio before any manual
  claim repair. Provider errors are sanitized; customer details and request bodies are not logged.
