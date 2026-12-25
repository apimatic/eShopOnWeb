# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (optional)

PublicApi uses Maxio Advanced Billing for recurring subscriptions. Catalog, basket, and order checkout are unchanged. Billing offers the configured product family's eligible cardless plans. It creates at most one subscription per shopper per Maxio site; cancellation, migration to a different plan, and metered usage are outside this API.

### Run locally against the sandbox

1. Install the `maxio-advanced-billing` plugin, the .NET 10 SDK (required to compile its generated SDK), and the ASP.NET Core 8 runtime. If the plugin is not in the sibling marketplace layout, export `MaxioSdkProject` as the absolute path to its `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` before building. The SDK is not vendored or available as a NuGet package; build agents need the same source reference. Where only the ASP.NET Core 10 runtime is available, set `DOTNET_ROLL_FORWARD=Major`.
2. From the repository root, if the sandbox credentials are not already in PublicApi user-secrets, import them without printing their values. In PowerShell:

   ```powershell
   @{
     'Maxio:ApiKey' = $env:MAXIO_API_KEY
     'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
     'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
   ```

   `Maxio:BaseUrl` is optional. An explicit base URL replaces subdomain address derivation, including any URL path prefix. Leave it unset for the provisioned US sandbox. In Development the API checks that Maxio identifies the site as a sandbox before accessing its catalog or making writes.
3. Run `dotnet dev-certs https --check --trust`, then start PublicApi on a port in your assigned block. In PowerShell:

   ```powershell
   $env:ASPNETCORE_ENVIRONMENT = 'Development'
   $env:UseOnlyInMemoryDatabase = 'true'
   $base = "https://localhost:$($env:APP_PORT_BLOCK_BASE)"
   dotnet run --project src/PublicApi --no-launch-profile --urls $base
   ```

   Keep this instance running through the entire check. In-memory mode loses claims and demo account IDs on restart; it is not for production or multi-instance use.
4. In Swagger at `/swagger`, call `POST /api/authenticate` with the seeded development shopper (`demouser@microsoft.com`, `Pass@word1`). Copy `token`, then use **Authorize** with `Bearer <token>` (without angle brackets). A storefront cookie is not an API credential.
5. Call `GET /api/subscription-plans`: Basic should show `2900` and Pro `29900`, both USD per month. Send `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}`. `201` confirms a new signup; `200` confirms an existing enrollment. A `202` with a `Location` means the app cannot yet confirm enrollment: poll the account URL rather than starting a new enrollment.
6. Call `GET /api/my-subscriptions`; expect one active Pro record with the recurring price, currency, and next billing date reported by Maxio. Replay the POST and confirm the same subscription ID. To test Basic, authenticate as the separate seeded admin shopper and submit `{"planHandle":"basic-plan"}`. Stop the host when done.

### Deployment and operations

- With no `Maxio:` settings, the rest of PublicApi still works and authenticated billing routes report `503`. Once you configure any of the billing keys, incomplete or unsafe configuration prevents startup. Store credentials in the deployment's secret store and restart the host to rotate them.
- Use the existing durable SQL Server catalog database and apply `AddBillingClaims` before serving traffic. Configure a dedicated, randomly generated `Jwt:SigningKey` for PublicApi outside Development; do not share it with other issuers or retain sample accounts in a deployment (including ones seeded previously by another host). The application fences writes in SQL Server but does not run a SQL Server in the local sandbox workflow.
- Cardless subscriptions use invoice-based collection: remittance on relationship-invoicing sites and invoice on legacy sites. The API does not collect card data. Billing amounts are integer cents; next billing dates and statuses are fetched from Maxio and can change there.
- The claim is stored before a billing write. A dropped or malformed response is reconciled by provider reference, never by sending another create. The reconciliation worker also checks pending claims. If a write remains pending indefinitely, investigate the Maxio record and claim before releasing it; a missing read alone does not prove the write did not happen.
