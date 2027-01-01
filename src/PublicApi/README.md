# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi uses Maxio Advanced Billing for recurring plans, enrollment, and account subscription status. The catalog shows active products in the configured family that support signup without a card. Maxio creates invoices for these enrollments using the collection method supported by the site. Subscription responses report the enrolled product's recurring price in cents, its currency, its state, and its next billing date when available.

| PublicApi configuration | Source |
| --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY`, stored in PublicApi user-secrets for local development |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` |
| `Maxio:BaseUrl` | Optional full API base address. When set, this takes precedence over the subdomain. |

Outside Development, the subscription routes require a private JWT signing key of at least 32 bytes. Configure `Jwt:SigningKey` in PublicApi and in Web if Web also issues tokens for PublicApi. The hosts need the same value.

### Verify against the sandbox

1. Start PublicApi with the sandbox values in user-secrets. Run `dotnet dev-certs https --trust` if the development certificate needs to be trusted. Use the PublicApi HTTPS port from your launch profile, within your assigned port block.

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In a second terminal, authenticate as the seeded `demouser@microsoft.com` shopper using the demo password. PublicApi returns the JWT in `token`. [Seeded demo password](../ApplicationCore/Constants/AuthorizationConstants.cs)

   ```powershell
   $api = 'https://localhost:22403'
   $login = Invoke-RestMethod "$api/api/authenticate" -Method Post -ContentType 'application/json' `
     -Body (@{ username = 'demouser@microsoft.com'; password = (Read-Host 'Demo password' -MaskInput) } | ConvertTo-Json)
   $headers = @{ Authorization = "Bearer $($login.token)" }
   ```

3. List the plans, then send a subscription request with a handle from the response. The sample Pro plan is USD 299 per month and Basic is USD 29 per month.

   ```powershell
   (Invoke-RestMethod "$api/api/subscription-plans" -Headers $headers).plans
   $body = '{ "productHandle": "eshop-pro" }'
   Invoke-RestMethod "$api/api/subscriptions" -Headers $headers -Method Post -ContentType 'application/json' -Body $body
   ```

4. Send the same POST again. The first enrollment returns `201 Created`. A replay returns `200 OK` with the same subscription ID. The account list should show that ID once.

   ```powershell
   (Invoke-RestMethod "$api/api/my-subscriptions" -Headers $headers).subscriptions
   ```

Each shopper has one Maxio customer and one enrollment per product handle. The application derives both references from the shopper's Identity ID and reads current billing data directly from Maxio. With the in-memory Identity database, seeded users receive new IDs after restart, so start a fresh verification flow each time. [Maxio customer references](https://ahshaikh.mintlify.app/api-reference/customers/create-customer) · [Maxio duplicate prevention](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention) · [Maxio subscription creation](https://ahshaikh.mintlify.app/api-reference/subscriptions/create-subscription)

