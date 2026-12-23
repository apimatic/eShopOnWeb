# Subscription billing

PublicApi exposes JWT-protected `GET /api/subscription-plans`, `POST /api/subscriptions` and `GET /api/my-subscriptions`. POST accepts `{ "productHandle": "..." }`. Prices are integer cents. The plan list uses the site's default currency and default product price; subscription responses use the subscription's actual price and currency. `nextBillingDate` is Maxio's `current_period_ends_at` (the next scheduled recurring assessment). Plans that require a payment method are identified in the list and cannot be purchased by this card-free flow.

The checkout creates invoice-collection subscriptions: `remittance` on relationship-invoicing sites and `invoice` on legacy sites. No card is charged. Maxio invoices are still payable; invoice collection and payment handling are operational responsibilities of the merchant. The account response includes `paymentCollectionMethod` and reads state directly from Maxio.

## Configuration

Set `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle` through a secret store or environment configuration. `Maxio:BaseUrl` optionally overrides the derived `https://{subdomain}.chargify.com` API URL; it may include a path prefix. The API requires HTTPS except for loopback test servers. Set `Maxio__BaseUrl` for a different Maxio region or a test server. The supplied `MAXIO_ENVIRONMENT` is a region label and is not needed when the default US URL is used.

In development, load the supplied environment variables into PublicApi's user-secrets (outside the repository):

```powershell
dotnet user-secrets set 'Maxio:ApiKey' $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set 'Maxio:Subdomain' $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set 'Maxio:ProductFamilyHandle' $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
```

Outside Development, PublicApi requires a secret `Jwt:SigningKey` of at least 32 UTF-8 bytes; any other token issuer, including Web, must use the same key. Development falls back to the reference app's publicly known sample key and must not be exposed as a production service. Store real secrets in a managed secret store. SQL Server identity migrations create the reservation table automatically on startup; use a durable, shared identity database across API instances.

## Local verification

Run from the repository root in PowerShell:

1. Start the API in one terminal:

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. In another terminal, get a JWT, inspect plans, subscribe and read the account:

   ```powershell
   $api = 'https://localhost:54843/api'
   $login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType 'application/json' -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($login.token)" }
   Invoke-RestMethod "$api/subscription-plans" -Headers $headers
   $body = @{ productHandle = 'eshop-pro' } | ConvertTo-Json
   Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body $body
   Invoke-RestMethod "$api/subscriptions" -Method Post -Headers $headers -ContentType 'application/json' -Body $body
   Invoke-RestMethod "$api/my-subscriptions" -Headers $headers
   ```

   Both POSTs return the same subscription. Try `basic-plan` as an alternative and check that a request without the bearer token is rejected. Only use the supplied sandbox credentials for this exercise. Stop the API when finished.

In-memory identity data and reservations disappear on restart, and the seeded user receives a new identity. Maxio's sandbox records persist. Use SQL Server for durable operation.

## Duplicate prevention and recovery

Maxio customer references are unique. The API derives a customer reference from the local identity ID and looks up the customer after a failed create. A database reservation, unique per site/family, user, and product handle, is committed before one subscription create is sent; the create also supplies Maxio's `uniqueness_token` and a generated subscription reference. A second request reads the subscription by reference. This limits a shopper to one subscription per plan, including canceled plans, until an operator resolves the reservation; resubscription and cancellation workflows are outside this feature.

Maxio's token is retained for a minimum of 60 minutes and a 409 does not establish whether the first request succeeded. A failed or interrupted create therefore leaves the reservation in place. If lookup cannot find it, the API returns 409 pending reconciliation instead of sending another create. An operator must inspect Maxio for the stored reference and resolve the outcome before changing a reservation. Never delete a reservation while a create could still complete. This also covers a crash immediately before the request was sent; availability is deliberately sacrificed to prevent duplicate billing. The in-memory provider only offers this protection for the life of one process.

Maxio sources: [authentication](https://developers.maxio.com/http/getting-started/authentication), [products in a family](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/product-families/list-products-for-product-family), [customers](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/customers/create-customer), [create subscription](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/create-subscription), [list subscriptions](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/list-subscriptions), [find subscription](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/find-subscription), [site](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/sites/read-site), and [duplicate prevention](https://developers.maxio.com/http/getting-started/about-the-api/duplicate-prevention).
