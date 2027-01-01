# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify subscription billing with the Maxio sandbox

1. From the repository root, import the supplied sandbox settings into the PublicApi user-secrets store. Run PublicApi in Development with the in-memory databases. Use the HTTPS port printed at startup.

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi

   dotnet dev-certs https --check --trust
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

2. Open `/swagger` on PublicApi. Use `POST /api/authenticate` with `demouser@microsoft.com` and the sample password `Pass@word1`. In Swagger's **Authorize** dialog, paste `Bearer ` followed by the response token.
3. Call `GET /api/subscription-plans`. This returns the configured family's available cardless plans, recurring prices in cents, currencies, and billing intervals.
4. Call `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}` or another handle from the list. `201 Created` returns the subscription ID, plan, recurring price, state, and next billing date. Repeat the request and check for `200 OK` with the same ID. You can include `firstName` and `lastName` to set the billing contact when Maxio creates the customer. Signup uses the email from the signed-in account.
5. Call `GET /api/my-subscriptions` and check that the subscription appears once. Sign in as another shopper to verify that their account has its own list.

Maxio invoices the customer for cardless subscriptions using the site's invoicing architecture. [Maxio payment collection methods](https://ahshaikh.mintlify.app/api-reference/subscriptions/create-subscription)

An optional `Maxio:BaseUrl` configuration value overrides the API base address. For deployment, provide the settings through a secret store or the standard .NET `Maxio__...` environment variables. Set a private `Authentication:JwtSigningKey` for PublicApi outside Development and share it with the Web host if it issues JWTs for PublicApi. Obtain a fresh JWT after updating an existing deployment so it includes the shopper's Identity user ID.

Maxio stores the customer and subscription references. The signup endpoint enrolls each account once per plan and returns the existing record on repeat requests. Maxio deduplicates concurrent writes for 60 minutes, and reference lookup finds existing records after that window. The account endpoint reads current subscription details from Maxio. With the in-memory Identity store, restarting creates new demo user IDs, so keep PublicApi running while following these steps. Persistent Identity storage preserves the link across restarts. [Maxio duplicate prevention](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention) · [Maxio subscription reference lookup](https://ahshaikh.mintlify.app/api-reference/subscriptions/find-subscription)

