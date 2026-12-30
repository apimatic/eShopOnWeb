# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscriptions

All three subscription endpoints use a PublicApi bearer token.

| Endpoint | Response |
| --- | --- |
| `GET /api/subscription-plans` | Current cardless plans in the configured Maxio product family, with price in cents, currency, and billing interval. |
| `POST /api/subscriptions` | The subscription's plan, price, state, and next billing time. Send `{ "planHandle": "<handle from the catalog>" }`. A repeated signup for the same account, family, and plan returns the existing subscription. |
| `GET /api/my-subscriptions` | Live Maxio subscriptions for the signed-in account. Returns `[]` if the account has no Maxio customer. |

Maxio stores the customer and subscription references derived from the application's Identity user ID. A persistent Identity database keeps that ID stable across restarts. The seeded in-memory accounts receive new IDs each time the API restarts. A signup still being created after a short wait returns `202 Accepted`. Check `/api/my-subscriptions` for its latest state and `nextBillingAt`.

### Run against the sandbox

1. From the repository root, load the sandbox credentials into PublicApi user-secrets. Set `Maxio:BaseUrl` only when using a custom API base address. Its path prefix is preserved.

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

2. Check the local HTTPS certificate with `dotnet dev-certs https --check --trust`. Start PublicApi on a port in your assigned block.

   ```powershell
   $env:ASPNETCORE_ENVIRONMENT = 'Development'
   $env:UseOnlyInMemoryDatabase = 'true'
   $port = [int]$env:APP_PORT_BLOCK_BASE + 3
   dotnet run --project src/PublicApi --no-launch-profile -- --urls "https://localhost:$port"
   ```

3. Open `/swagger/index.html` on that address. Call `POST /api/authenticate` with `demouser@microsoft.com` and the seeded password `Pass@word1`. Copy the response token into Swagger's Authorize dialog as `Bearer <token>`.
4. Call `GET /api/subscription-plans`. Copy the Pro or Basic handle and submit it to `POST /api/subscriptions`. Confirm the chosen plan, its monthly price, `active` state, and a future `nextBillingAt`.
5. Submit the same handle again and check that the response keeps the same subscription ID. Call `GET /api/my-subscriptions` and confirm it contains that ID once.

For deployed environments, configure a private `Jwt:SigningKey` of at least 32 bytes. Configure the same key on Web if it issues bearer tokens for PublicApi.

Cardless signup uses remittance on Relationship Invoicing sites and invoice collection on legacy Statements sites. The account displays the recurring product price and next scheduled assessment from Maxio. [Maxio product families](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/product-families.md#list-products-for-product-family) · [Maxio customers](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/customers.md) · [Maxio subscriptions](https://github.com/maxio-com/ab-dotnet-sdk/blob/main/doc/controllers/subscriptions.md#create-subscription) · [Maxio subscription states](https://docs.maxio.com/billing/subscriptions/management/subscription-states/understand-subscription-states)

