# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify subscription billing

The API uses the SDK source bundled with the Maxio Advanced Billing plugin and builds with the .NET 10 SDK. If the plugin is installed elsewhere, set the `MaxioSdkProject` environment variable to the full path to the plugin's `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`.

1. Put the sandbox values in PublicApi user-secrets. The setup below reads the supplied environment variables without printing their values. To target a proxy or stub, set the optional `Maxio:BaseUrl` to its full base address. If omitted, the SDK uses the configured site subdomain.

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

2. Start PublicApi with the existing launch profile. The launch profile sets the Development environment so PublicApi loads user-secrets. Use the HTTPS URL assigned to that profile. If the host lacks the .NET 8 runtime, set `$env:DOTNET_ROLL_FORWARD = 'Major'` before starting.

   ```powershell
   dotnet dev-certs https --check --trust
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. Open `/swagger` on the PublicApi HTTPS URL. Run `POST /api/authenticate` with the demo shopper `demouser@microsoft.com` and password `Pass@word1`. In Swagger's **Authorize** dialog, enter `Bearer ` followed by the returned token.
4. Run `GET /api/subscription-plans` and choose a returned plan handle. In the supplied sandbox, `eshop-pro` is USD 299/month and `basic-plan` is USD 29/month.
5. Run `POST /api/subscriptions` with a body such as `{"planHandle":"eshop-pro"}`. A new enrollment returns HTTP 201 with the subscription ID, plan, price in cents, currency, state, and next billing date. Run the same request again and confirm HTTP 200 with the same ID. HTTP 409 means Maxio is still confirming an earlier enrollment.
6. Run `GET /api/my-subscriptions` and confirm the enrolled plan appears. Sign in separately as `admin@microsoft.com` with the demo password and confirm its account does not show the shopper's enrollment.

Cardless enrollment uses Maxio's manual invoice collection mode. Maxio owns the subscription state and recurring invoice schedule. The SQL-backed Identity database holds the write claims, and its migration adds the claims table. In-memory mode resets local users and claims on restart. An unresolved write keeps its claim and is reconciled by its Maxio reference on subsequent enrollment requests.

Outside Development, billing requires a private `Authentication:JwtSigningKey` of at least 32 bytes. Configure the same key on the Web host if it issues tokens accepted by PublicApi.

