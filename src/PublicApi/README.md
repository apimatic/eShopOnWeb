# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify Maxio subscriptions

1. With the sandbox environment variables present, store the credentials in the PublicApi user-secrets store from the repository root. The optional `Maxio:BaseUrl` setting overrides the entire API base address. Leave it unset to use the configured site subdomain on `chargify.com`.

   ```powershell
   dotnet user-secrets set 'Maxio:ApiKey' "$env:MAXIO_API_KEY" --project src/PublicApi
   dotnet user-secrets set 'Maxio:Subdomain' "$env:MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
   dotnet user-secrets set 'Maxio:ProductFamilyHandle' "$env:MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
   ```

2. Check the development certificate and start PublicApi with the in-memory database. The launch profile uses port `19223` in this workspace.

   ```powershell
   dotnet dev-certs https --check --trust
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. In another PowerShell terminal, get a fresh JWT and list the plans that support cardless signup in the configured family.

   ```powershell
   $api = 'https://localhost:19223/api'
   $login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType 'application/json' `
       -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($login.token)" }
   (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
   ```

4. Subscribe to Pro twice and read the account list. Expect `201` followed by `200` with the same Maxio subscription ID. The confirmation includes the product, recurring price in cents, currency, state, and next billing date. Use `basic-plan` to try the alternate plan.

   ```powershell
   $body = '{"productHandle":"eshop-pro"}'
   1..2 | ForEach-Object {
       $response = Invoke-WebRequest "$api/subscriptions" -Headers $headers -Method Post `
           -ContentType 'application/json' -Body $body
       $response.StatusCode
       $response.Content | ConvertFrom-Json
   }
   (Invoke-RestMethod "$api/my-subscriptions" -Headers $headers).subscriptions
   ```

Paid cardless signups use Maxio's invoice collection mode. Each shopper has one Maxio customer reference derived from their Identity user ID and one subscription reference per product handle. A repeat signup returns the existing subscription, including its current state. The seeded users receive new IDs after an in-memory restart, so obtain a fresh token and keep a single PublicApi process running for the verification. A persistent Identity database preserves those IDs across restarts.

Maxio documents the catalog, billing, and collection contracts in its official .NET SDK. [Product families](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/product-families.md#list-products-for-product-family) · [Customers](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/customers.md) · [Subscriptions](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/subscriptions.md) · [Collection methods](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/models/collection-method.md)

