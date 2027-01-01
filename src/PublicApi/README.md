# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscriptions

| Endpoint | Result |
| --- | --- |
| `GET /api/subscription-plans` | Available plans in the configured Maxio product family, including recurring price in cents, currency, and billing interval |
| `POST /api/subscriptions` | Accepts `{"planHandle":"eshop-pro"}` and returns the subscription ID, plan, price, currency, state, and next billing date |
| `GET /api/my-subscriptions` | Lists the authenticated shopper's subscriptions from Maxio |

All three endpoints require a JWT issued by PublicApi. A new enrollment returns
`201 Created`. Repeating the same plan for the same account returns the original
enrollment with `200 OK`, including its current state if it has since ended. When
Maxio is still processing a concurrent signup, the API may return `503` with
`Retry-After`. Repeat the same POST to retrieve the enrollment.

The API offers unarchived plans that have handles and support signup without a
payment profile. It uses Maxio remittance collection for these signups. The sample
Identity model stores email with no name fields, so new Maxio customers use the
account email and the name “eShop Shopper.” Maxio stores an eShop account reference
and an enrollment reference, allowing the API to read billing state directly.
Restarting the in-memory demo recreates the Identity accounts with new IDs.

### Verify against the sandbox

1. From the repo root in PowerShell, load the sandbox values into PublicApi's
   .NET user-secrets store.

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

   The optional `Maxio:BaseUrl` setting overrides the subdomain-derived address
   and may include an API path prefix.

2. Verify the HTTPS certificate and start PublicApi on its assigned launch profile.

   ```powershell
   dotnet dev-certs https --check --trust
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. In a second PowerShell terminal, sign in as the seeded shopper and run the
   three endpoint calls. Use the HTTPS URL printed by the host if the launch
   profile differs.

   ```powershell
   $api = "https://localhost:$([int]$env:APP_PORT_BLOCK_BASE + 3)"
   $login = Invoke-RestMethod "$api/api/authenticate" -Method Post -ContentType 'application/json' `
       -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($login.token)" }
   Invoke-RestMethod "$api/api/subscription-plans" -Headers $headers
   $signup = @{ Uri = "$api/api/subscriptions"; Headers = $headers; Method = 'Post'
       ContentType = 'application/json'; Body = '{"planHandle":"eshop-pro"}' }
   Invoke-RestMethod @signup
   Invoke-RestMethod @signup
   Invoke-RestMethod "$api/api/my-subscriptions" -Headers $headers
   ```

   Both POST responses should have the same ID. The account list should show one
   Pro enrollment at `29900` cents in `USD`, with an active state and next billing
   date. Use `basic-plan` in the signup body to verify the alternate plan.

Maxio API references

- [Authentication](https://ahshaikh.mintlify.app/introduction/authentication)
- [List products by family](https://ahshaikh.mintlify.app/api-reference/product-families/list-products-for-product-family) and [read the site currency](https://ahshaikh.mintlify.app/api-reference/sites/read-site)
- [Create a customer](https://ahshaikh.mintlify.app/api-reference/customers/create-customer) and [look up a customer by reference](https://ahshaikh.mintlify.app/api-reference/customers/read-customer-by-reference)
- [Create a subscription](https://ahshaikh.mintlify.app/api-reference/subscriptions/create-subscription), [find it by reference](https://ahshaikh.mintlify.app/api-reference/subscriptions/find-subscription), and [list a customer's subscriptions](https://ahshaikh.mintlify.app/api-reference/customers/list-customer-subscriptions)
- [Duplicate prevention](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention)

