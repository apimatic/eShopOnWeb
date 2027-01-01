# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify Maxio subscriptions

1. Load the sandbox settings into PublicApi user-secrets from the repository root. Skip this command if the secrets are already loaded.

   ```powershell
   @{
       'Maxio:ApiKey' = $env:MAXIO_API_KEY
       'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
       'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

   Set `Maxio:BaseUrl` only when you need an explicit API base address. The override can include a path prefix.

2. Start PublicApi with the in-memory databases and open `/swagger` on the HTTPS address reported by the host. The `PublicApi` launch profile uses the assigned port block in this workspace.

   ```powershell
   dotnet dev-certs https --check --trust
   $env:DOTNET_ROLL_FORWARD = 'Major'
   $env:UseOnlyInMemoryDatabase = 'true'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. Call `POST /api/authenticate` with `{"username":"demouser@microsoft.com","password":"Pass@word1"}`. In Swagger, select **Authorize** and enter `Bearer` followed by a space and the returned token. Use a fresh token after a restart because the in-memory store reseeds users with new IDs.
4. Call `GET /api/subscription-plans`. Confirm that `eshop-pro` is `29900` cents and `basic-plan` is `2900` cents, both in USD per month. The API lists active products in the configured family that support cardless signup.
5. Call `POST /api/subscriptions` with `{"productHandle":"eshop-pro","firstName":"Sandbox","lastName":"Shopper"}`. Expect `201 Created` with the plan, recurring price, state, and `nextBillingAt`. Repeat the call to get `200 OK` with the same subscription ID. Names are optional and apply when the billing customer is first created.
6. Call `GET /api/my-subscriptions` with the same token and confirm the subscription ID appears. Authenticate as `admin@microsoft.com` with the same demo password to verify that the second account has its own subscription list.

Cardless signup uses invoice collection. The same account and product handle resolve to the same enrollment through Maxio customer and subscription references. A `409` during an in-flight signup can be retried with the same product handle. Maxio stores the subscriptions, and account lookup depends on the Identity user ID remaining stable. [Maxio subscription signup](https://ahshaikh.mintlify.app/core-concepts/subscription-signup#payment-methods) · [Maxio duplicate prevention](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention)

