# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Verify Maxio subscriptions

1. From the repository root, load the sandbox settings into PublicApi user-secrets. If the settings are already loaded, start with step 2.

   ```powershell
   @{
     'Maxio:ApiKey' = $env:MAXIO_API_KEY
     'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
     'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json -Compress | dotnet user-secrets set --project src/PublicApi
   ```

2. Start PublicApi with its HTTPS launch profile. Open `/swagger` at the HTTPS address printed by the host.

   ```powershell
   dotnet dev-certs https --check --trust
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. Call `POST /api/authenticate` with the sample shopper `demouser@microsoft.com` and the demo password in [AuthorizationConstants.cs](../ApplicationCore/Constants/AuthorizationConstants.cs). In Swagger, select **Authorize** and enter `Bearer <token>` using the returned JWT.
4. Call `GET /api/subscription-plans`. The sandbox lists `eshop-pro` at 29,900 cents per month and `basic-plan` at 2,900 cents per month in USD.
5. Call `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}`. Expect HTTP 201 and a subscription ID, the plan, the price in cents, the Maxio state, and `nextBillingAt`. Repeat the request and expect HTTP 200 with the same ID.
6. Call `GET /api/my-subscriptions` and confirm that the subscription appears once. You can also enroll in Basic using its handle.

### Configuration and enrollment

The app derives the API address from `Maxio:Subdomain`. Set `Maxio:BaseUrl` to override the full API base address, including any path prefix. Plan availability comes from the configured Maxio product family. The API lists active, cardless plans and uses Maxio invoice collection for enrollment.

Maxio holds the customer, price, state, and billing dates. Repeating an enrollment for the same account and plan returns the original subscription. After an interrupted create, the API looks up the Maxio reference on each retry. A 409 means the outcome is still unconfirmed. For a persistent 409, use the reference in the identity database's `SubscriptionEnrollments` table to reconcile the attempt in Maxio. Release the reservation only after confirming the original request has ended and created no subscription.

Use the existing SQL Server identity store and its migrations for durable enrollment reservations across instances and restarts. In-memory mode resets local identity accounts and reservations on restart while Maxio retains sandbox records. For deployments, configure a shared, private base64 signing key of at least 32 decoded bytes in `SubscriptionJwt:SigningKey` and secure the sample accounts before connecting a live billing site. PublicApi generates a process-local signing key if no key is configured.

