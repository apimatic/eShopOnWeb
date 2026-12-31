# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

The JWT-authenticated endpoints are `GET /api/subscription-plans`, `POST /api/subscriptions` with `{ "planHandle": "..." }`, and `GET /api/my-subscriptions`. List responses have `items` and `truncated`; subscription prices are in cents. The subscription response reports the provider's state, currency, price and current period end as the next billing date. Creation uses remittance collection; an active subscription does not mean its invoice has been paid. The Maxio site must support remittance and the selected product must support the intended cardless signup.

The application binds `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, and optional `Maxio:BaseUrl` from configuration. The latter replaces the SDK base URL verbatim. For a development sandbox, put the supplied environment variables into user-secrets from the repository root:

```powershell
dotnet user-secrets set 'Maxio:ApiKey' $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set 'Maxio:Subdomain' $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set 'Maxio:ProductFamilyHandle' $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
```

Use the sandbox site's credentials and subdomain. For deployment, supply the same configuration keys through a secure configuration provider. Restart the process after rotating a credential. The SDK does not declare a separate sandbox environment; the configured site determines the target.

Outside development, both Web and PublicApi require the same private `Jwt:SigningKey` (at least 32 UTF-8 bytes), supplied through their configuration. Development falls back to the reference application's publicly known demo key; never use that key for deployment. Configure this key on both hosts so Web-issued tokens remain valid at PublicApi.

The SDK is referenced in place from the installed `maxio-advanced-billing` plugin. If it is installed elsewhere, build with `-p:MaxioSdkProject=<absolute path to MaxioAdvancedBilling.csproj>` or adjust the project reference; the SDK is not copied into this repository.

### Verify locally

1. Run `dotnet dev-certs https --check --trust`, then start PublicApi with `$env:UseOnlyInMemoryDatabase='true'; $env:DOTNET_ROLL_FORWARD='Major'; dotnet run --project src/PublicApi --launch-profile PublicApi`.
2. In another PowerShell session, obtain the PublicApi bearer token and fetch plans:

   ```powershell
   $base = 'https://localhost:19463'
   $login = @{ username = 'demouser@microsoft.com'; password = 'Pass@word1' } | ConvertTo-Json
   $token = (Invoke-RestMethod "$base/api/authenticate" -Method Post -ContentType 'application/json' -Body $login).token
   $headers = @{ Authorization = "Bearer $token" }
   $plans = Invoke-RestMethod "$base/api/subscription-plans" -Headers $headers
   $plans.items
   ```

3. Select a returned handle, subscribe, then read the account:

   ```powershell
   $body = @{ planHandle = ($plans.items | Where-Object handle -eq 'eshop-pro').handle } | ConvertTo-Json
   Invoke-RestMethod "$base/api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body $body
   Invoke-RestMethod "$base/api/my-subscriptions" -Headers $headers
   ```

   A repeated request for the same user and plan returns the same subscription. Concurrent requests may receive `409` while the first request is being processed; retry to retrieve the result. The port shown is this checkout's PublicApi launch profile; use your assigned port if it differs.

The identity database stores a primary-key claim before each customer or subscription write. A failed connection triggers a provider lookup using the application reference. If the result is still unknown, the claim stays in place and later requests retry the lookup rather than issue another write. A persistent SQL identity database and its `AddBillingClaims` migration are required for protection across restarts and instances. The requested in-memory mode loses claims and seeded user IDs on restart, so it cannot provide that guarantee. If a claim remains unresolved, investigate the corresponding provider reference before an operator removes it; a missing lookup alone does not prove the original write failed. One subscription per user and plan is currently supported, including after cancellation.

