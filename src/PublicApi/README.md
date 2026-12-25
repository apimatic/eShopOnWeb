# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

The authenticated API exposes `GET /api/subscription-plans`, `POST /api/subscriptions` (JSON `{ "productHandle": "..." }`), and `GET /api/my-subscriptions`. Prices are in the site's currency in cents. Enrollment uses manual invoice/remittance collection; no card is collected. The provider remains the source of subscription state, price and renewal date.

The Maxio SDK project is supplied by the installed `maxio-advanced-billing` plugin, not NuGet or this repository. The default project reference expects the plugin in the sibling `codex-home` directory. On another machine set the MSBuild property or environment variable `MaxioSdkProject` to the absolute path of that plugin's `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` before building. The SDK requires a .NET 10 SDK to compile; the app targets .NET 8.

The PublicApi binds `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, and optional `Maxio:BaseUrl`. The first three can also come from `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, and `MAXIO_DEFAULT_PRODUCT_FAMILY`; `Maxio__*` environment settings override those aliases. A configured `Maxio:BaseUrl` is used as the SDK base URL. `MAXIO_ENVIRONMENT` does not select a sandbox in the SDK: use credentials and a subdomain belonging to the intended site. This machine's sandbox credentials were loaded into PublicApi user-secrets.

`Jwt:SigningKey` must be a private, randomly generated key of at least 32 bytes. The same value must be configured for Web and PublicApi if Web issues tokens consumed by PublicApi. Separate development secrets were set for both projects on this machine. Configure a shared secret store in deployment; never use the example app's old public key. Demo identities are seeded only in Development. Existing deployments must remove or secure any demo identities previously seeded in their databases.

For SQL Server, apply the Catalog database migrations before serving traffic. The billing claim table prevents concurrent duplicate creates across instances. Claims with uncertain outcomes are checked against Maxio in the background and retained if no result can be established; a repeated request returns 409 while pending. An operator must investigate a claim that stays unresolved before deciding whether to remove it. The in-memory demo database loses users and claims on restart and cannot provide this protection across restarts or independent processes.

### Verify locally (PowerShell)

1. With the sandbox environment variables present, run `dotnet build src/PublicApi/PublicApi.csproj`. Set `$env:DOTNET_ROLL_FORWARD = 'Major'` if the .NET 8 runtime is missing, and set `$env:UseOnlyInMemoryDatabase = 'true'` on machines without SQL Server.
2. Start the API with `dotnet run --project src/PublicApi --launch-profile PublicApi`. The assigned HTTPS URL is `https://localhost:57783`. Trust the development certificate if required with `dotnet dev-certs https --trust`.
3. In another PowerShell window, authenticate and list plans:

   ```powershell
   $url = 'https://localhost:57783'
   $auth = Invoke-RestMethod "$url/api/authenticate" -Method Post -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($auth.token)" }
   Invoke-RestMethod "$url/api/subscription-plans" -Headers $headers
   ```

4. Choose an offered handle, subscribe, and read the account. Repeating the POST for the same user and plan returns the existing subscription once settled; simultaneous requests can return 409 while the first is in progress.

   ```powershell
   Invoke-RestMethod "$url/api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body '{"productHandle":"eshop-pro"}'
   Invoke-RestMethod "$url/api/my-subscriptions" -Headers $headers
   ```

5. Stop the API with Ctrl+C when finished. In-memory users are recreated on restart, so the next run is a new demo account from the billing integration's perspective.

