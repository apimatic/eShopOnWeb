# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi reads the plan catalog and subscription status from Maxio Advanced Billing. Enrollment uses the plan's regular price and recurring invoice collection. Each Identity account can enroll once per plan, and an account can enroll in more than one plan.

| Route | Result |
| --- | --- |
| `GET /api/subscription-plans` | Available plans in the configured family, including price in cents, currency, and billing interval |
| `POST /api/subscriptions` | Accepts `{"planHandle":"eshop-pro"}` and returns the subscription ID, plan, price, state, and next billing date |
| `GET /api/my-subscriptions` | Current Maxio subscriptions for the authenticated account |

### Verify in the sandbox

1. The build references the SDK project bundled with the installed Maxio plugin. If your plugin lives in another location, set `MaxioSdkRoot` to its `sdk/dotnet` directory before building.
2. The sandbox settings are loaded into PublicApi's .NET user-secrets on this machine. On a new checkout, import them from the supplied environment variables using PowerShell.

   ```powershell
   @{
     'Maxio:ApiKey' = $env:MAXIO_API_KEY
     'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
     'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi/PublicApi.csproj
   ```

3. From the repository root, build and run PublicApi on a port in your assigned block.

   ```powershell
   dotnet dev-certs https --check --trust
   dotnet build eShopOnWeb.sln
   $env:ASPNETCORE_ENVIRONMENT = 'Development'
   $env:UseOnlyInMemoryDatabase = 'true'
   $api = "https://localhost:$($env:APP_PORT_BLOCK_BASE)"
   dotnet run --project src/PublicApi/PublicApi.csproj --no-build --no-launch-profile --urls $api
   ```

4. Open `$api/swagger` in your browser using the value of `$api` from the previous step. Call `POST /api/authenticate` with the seeded demo account `demouser@microsoft.com` and its password `Pass@word1`. In Swagger's **Authorize** dialog, enter `Bearer <token>` using the returned token.
5. Call `GET /api/subscription-plans` and confirm Pro at 29900 USD cents monthly and Basic at 2900 USD cents monthly. Submit Pro to `POST /api/subscriptions` twice with `{"planHandle":"eshop-pro"}`. Both successful responses should show the same subscription ID. A concurrent request can return 409 while Maxio is finalizing the first request. Repeating the same request checks for its result.
6. Call `GET /api/my-subscriptions`. Confirm Pro appears once with its price, state, and next billing date. If Maxio is still processing the signup, it can briefly report `pending` with a null date. Submit `{"planHandle":"basic-plan"}` to verify a second plan can be enrolled independently.

### Deployment settings

Set `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle` in the host's secret and configuration providers. An optional `Maxio:BaseUrl` supplies the complete base address, including any path prefix. Restart PublicApi after rotating the API key. Development enrollment checks that Maxio identifies the site as a test site.

Use the existing persistent Identity database for production. Its billing-claims migration prevents duplicate writes across PublicApi instances. Under the in-memory provider, restarting replaces the seeded Identity accounts and clears their write claims. Existing billing records remain in Maxio under their original account references.

Outside Development, enabling billing requires a private `Authentication:JwtSigningKey` of at least 32 bytes. Configure the same key on every PublicApi instance and use dedicated application accounts for deployment. Tokens issued before this feature was installed must be renewed through `POST /api/authenticate` to carry the Identity account ID.

If a write's outcome is uncertain, another request for the same plan rechecks Maxio using the original reference. The claim stays in place while the outcome is unresolved. An operator can remove an unresolved claim after independently establishing that Maxio never performed the write.

