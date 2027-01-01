# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify Maxio subscriptions

1. Load the sandbox settings into PublicApi user-secrets from the solution root. Set the three environment variables through your credential source first.

   ```powershell
   @{
     'Maxio:ApiKey' = $env:MAXIO_API_KEY
     'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
     'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi | Out-Null
   ```

   The subdomain selects the site. Development checks that the site reports test mode. An optional `Maxio:BaseUrl` supplies the complete base address, including any path prefix.

2. Check the dev certificate and start PublicApi on its assigned HTTPS port. The example uses the PublicApi offset in this workspace's port block.

   ```powershell
   dotnet dev-certs https --check --trust
   $env:DOTNET_ROLL_FORWARD = 'Major'
   $env:ASPNETCORE_ENVIRONMENT = 'Development'
   $env:UseOnlyInMemoryDatabase = 'true'
   $port = [int]$env:APP_PORT_BLOCK_BASE + 3
   dotnet run --project src/PublicApi --no-launch-profile --urls "https://localhost:$port"
   ```

3. In another terminal, get a bearer token for the seeded shopper and list the plans.

   ```powershell
   $api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)/api"
   $auth = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json `
     -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($auth.token)" }
   Invoke-RestMethod "$api/subscription-plans" -Headers $headers
   ```

4. Enroll using a product handle from the list, repeat the POST, then check the account. The first successful enrollment returns HTTP 201. A repeat returns HTTP 200 with the same subscription ID. A concurrent request can return HTTP 409 while Maxio confirms the first submission. Repeat the same request to retrieve the confirmed subscription.

   ```powershell
   $request = @{
     Uri = "$api/subscriptions"
     Method = 'Post'
     ContentType = 'application/json'
     Headers = $headers
     Body = '{"productHandle":"eshop-pro"}'
   }
   Invoke-WebRequest @request | Select-Object StatusCode, Content
   Invoke-WebRequest @request | Select-Object StatusCode, Content
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers
   ```

   The seeded Pro plan is USD 299 per month and Basic (`basic-plan`) is USD 29 per month. Check the plan, recurring price, state, and `nextBillingAt` in the response. These enrollments use invoice billing, so Maxio generates invoices at renewal.

## Deployment behavior

- Set a private, random `Jwt:SigningKey` of at least 32 bytes for consistent tokens across hosts and restarts. Share it with Web if Web-issued JWTs must also work on PublicApi. With the default ephemeral key, issued tokens are tied to the current PublicApi process. Secure the reference app's seeded demo accounts before deployment.
- Use the existing SQL Server Identity database for durable enrollment reservations. The Identity migration creates `MaxioEnrollmentAttempts`. In-memory mode recreates the seed users with new IDs on restart, while earlier sandbox billing records remain in Maxio.
- Enrollment is idempotent per account and product handle. After an ambiguous provider failure, retrying checks Maxio by reference. If the attempt stays pending, reconcile the reference in Maxio before clearing its database reservation. Clear it only after confirming Maxio did not create the subscription.

Maxio Advanced Billing API reference links are available for [authentication](https://ahshaikh.mintlify.app/introduction/authentication), [product family plans](https://ahshaikh.mintlify.app/api-reference/product-families/list-products-for-product-family), [customer references](https://ahshaikh.mintlify.app/api-reference/customers/read-customer-by-reference), and [subscription signup](https://ahshaikh.mintlify.app/api-reference/subscriptions/create-subscription).

