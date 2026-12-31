# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify Maxio subscriptions

1. From the repository root, load the sandbox settings into the PublicApi user-secrets store. The optional `Maxio:BaseUrl` setting overrides the derived US site address and can include an API path prefix.

   ```powershell
   @{
     'Maxio:ApiKey' = $env:MAXIO_API_KEY
     'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
     'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

2. Check the dev certificate and start PublicApi with in-memory databases. Use the HTTPS URL printed at startup to open `/swagger`.

   ```powershell
   dotnet dev-certs https --check --trust
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. Send `POST /api/authenticate` with `{"username":"demouser@microsoft.com","password":"Pass@word1"}`. In Swagger's **Authorize** dialog, paste `Bearer ` followed by the returned token. Use a fresh token because the subscription endpoints require the Identity user ID claim.
4. Call `GET /api/subscription-plans`. Find `eshop-pro` at USD 299.00 per month and `basic-plan` at USD 29.00 per month. The API returns integer cents and the billing interval.
5. Send `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}`. Expect `201`, the chosen plan, its price, `active` state and `nextBillingDate`. Submit the same request again and expect `200` with the same subscription ID. You can use `basic-plan` to verify the alternate price.
6. Call `GET /api/my-subscriptions` with the same JWT. The subscription appears in the response. A different shopper's JWT returns that shopper's own subscriptions. All three subscription endpoints return `401` without a JWT.

The integration enrolls plans that accept signups without a card using Maxio's remittance collection method. Maxio issues invoices. Each eShop identity can enroll once per plan through this endpoint. A replay returns the existing subscription and its current billing state. Maxio stores both account and subscription references. With in-memory Identity, restarting the API reseeds the demo users with new IDs.

Outside Development, subscription endpoints require a private `Jwt:SigningKey` of at least 32 bytes. Set the same key in PublicApi and Web when both issue API tokens, and use persistent Identity storage to keep shopper IDs stable across restarts.

The Maxio API contract is documented in the official [.NET SDK](https://github.com/maxio-com/ab-dotnet-sdk/tree/11.0.0/doc/controllers) and [OpenAPI export](https://developers.maxio.com/static/exports/maxio-advanced-billing-openapi3yaml.yaml).

