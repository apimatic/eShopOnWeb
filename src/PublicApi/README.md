# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi uses Maxio Advanced Billing for the plan catalog, customer records and subscription state. Basket and order processing are independent.

### Run the sandbox

1. Use .NET SDK 10 and install the Maxio Advanced Billing plugin. The SDK project reference defaults to the plugin cache under `CODEX_HOME`. On another workstation or CI runner, set the MSBuild property or environment variable `MaxioSdkProject` to the absolute path of the installed plugin's `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`. The plugin source stays outside this repository.
2. From the repository root, import sandbox settings into PublicApi's user-secrets and start the API. The import is only needed on a new machine or after rotation.

   ```powershell
   @{
     'Maxio:ApiKey' = $env:MAXIO_API_KEY
     'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
     'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   $env:DOTNET_ROLL_FORWARD = 'Major'
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. In a second PowerShell session, authenticate and browse the catalog. Use the HTTPS address printed by PublicApi if your port assignment differs.

   ```powershell
   $api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
   $login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($login.token)" }
   $plans = (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
   $plans | Format-Table
   ```

4. Choose a handle from the response. The following example uses the demo Pro plan. Each POST uses the authenticated shopper. Sending it twice should show one subscription ID with `created` changing from true to false on a fresh account.

   ```powershell
   $body = @{ productHandle = 'eshop-pro' } | ConvertTo-Json
   1..2 | ForEach-Object {
     Invoke-RestMethod "$api/subscriptions" -Headers $headers -Method Post -ContentType application/json -Body $body | ConvertTo-Json -Depth 5
   }
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers | ConvertTo-Json -Depth 5
   ```

### Behavior and deployment

- All three routes require a fresh PublicApi JWT with the Identity user ID. Each POST takes only `productHandle`. Maxio receives the account email and neutral names because this app stores no first or last name. Enrollment uses remittance without card capture. The prices are integer cents per displayed interval. A null next billing date means Maxio supplied no date.
- The catalog excludes archived products and products requiring a card. `isTruncated` indicates the page limit was reached. POST rechecks the live catalog before writing. Each shopper can hold one enrollment per plan. Repeating a request returns the provider's current state, including any cancellation. It does not reactivate a subscription.
- HTTP 201 confirms a new enrollment and 200 identifies a replay. A 409 means a write is still unconfirmed. Check the account before retrying. A 422 indicates enrollment rejection. Provider outages and timeouts return 5xx responses without provider payloads.
- The catalog database stores duplicate-prevention claims. SQL Server uses the application's existing migration path. Use shared, persistent catalog and Identity databases across production instances. In-memory mode resets both claims and seeded user IDs at restart, while sandbox enrollments persist. A claim with no provider ID blocks another create until a lookup confirms the result. Investigate persistent unresolved claims against Maxio before clearing any claim.
- The three section keys above take precedence over their single-underscore environment fallbacks. The optional `Maxio:BaseUrl` (`Maxio__BaseUrl` in the environment) replaces the site-derived address, including any path prefix. Use only a trusted HTTPS endpoint outside isolated tests. The sandbox is selected by its site and credentials. The SDK has regional endpoints and no separate sandbox switch. Restart PublicApi after rotating settings.
- Before deploying, set the same high-entropy `ESHOP_JWT_SIGNING_KEY` on Web and PublicApi and disable the reference app's demo accounts. The built-in signing key and passwords are public.
- To run the offline tests, set `$env:DOTNET_ROLL_FORWARD = 'Major'`, clear any inherited host URL with `$env:ASPNETCORE_URLS = $null` in the test shell and run `dotnet test eShopOnWeb.sln`. The subscription tests use the real SDK with an in-process HTTP handler.

