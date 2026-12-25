# Subscriptions in PublicApi

These endpoints use Maxio Advanced Billing directly. They do not create basket items, orders, or a local subscription ledger. No background process, schema change or webhook is needed to see current state.

## Try it in a sandbox

1. From the repository root, with the sandbox environment variables available, load PublicApi's **development** secrets once (PowerShell). Do not commit the values or put them in a launch profile.

   ```powershell
   @{
     'Maxio:ApiKey' = $env:MAXIO_API_KEY
     'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
     'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
   ```

   The API uses `https://{subdomain}.chargify.com` by default. `Maxio:BaseUrl` optionally replaces the entire base address, including any path prefix. Use HTTPS (HTTP is allowed only on loopback). Only configure trusted hosts: this is where the API key goes. `MAXIO_ENVIRONMENT` isn't a fifth configuration key. The site and API key select the sandbox; check that `site.test` is true before live testing. Other environments can supply the same section via a secret provider or `Maxio__ApiKey`, `Maxio__Subdomain`, `Maxio__ProductFamilyHandle` and optionally `Maxio__BaseUrl`.

2. Start the API:

   ```powershell
   $env:UseOnlyInMemoryDatabase = 'true'
   $env:DOTNET_ROLL_FORWARD = 'Major'
   dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. In a second PowerShell window, use the HTTPS address printed by the PublicApi profile. Sign in, choose a plan by its returned handle, and subscribe. **This creates a real sandbox subscription and invoice.**

   ```powershell
   $api = 'https://localhost:56343/api'
   $login = Invoke-RestMethod "$api/authenticate" -Method Post -ContentType application/json -Body '{"username":"demouser@microsoft.com","password":"Pass@word1"}'
   $headers = @{ Authorization = "Bearer $($login.token)" }
   (Invoke-RestMethod "$api/subscription-plans" -Headers $headers).plans
   $body = @{ planHandle = 'eshop-pro' } | ConvertTo-Json
   $signup = Invoke-RestMethod "$api/subscriptions" -Method Post -ContentType application/json -Headers $headers -Body $body
   $signup.subscription | ConvertTo-Json
   (Invoke-RestMethod "$api/my-subscriptions" -Headers $headers).subscriptions | ConvertTo-Json
   ```

   Repeat the POST: expect `200` with the same subscription ID, not a second invoice. Compare `plan`, `state` and `nextBillingDate` with the account response. Prices are integer cents in the stated currency; `interval` and `intervalUnit` specify the recurring period. `nextBillingDate` is Maxio's `next_assessment_at` including its offset, or null when none is scheduled. No card is charged: collection is by remittance (invoice on legacy sites).

4. Run the automated tests with `dotnet test tests/PublicApiIntegrationTests`. They use a simulated HTTP handler, not sandbox writes.

## Behavior and operational notes

- All three routes require a PublicApi bearer token. Obtain a fresh token after upgrading: account operations use the immutable Identity ID in the name identifier claim, not a submitted customer ID, username, or email. Identity supplies the email; the sample lacks personal names so new customers use the neutral display label **eShop Customer**.
- The catalog lists unarchived products with handles that do not require a card in the configured family. The server revalidates the selection before writing. Only `planHandle` is accepted. Invalid requests return 400, unavailable plans 404, rejected enrollments 422, and provider/configuration failures 502/503/504. No provider payload is returned on error.
- Maxio's unique customer reference is `eshop-{Identity ID}`. A deterministic subscription reference binds that user, family and plan. Repeating a selection returns the existing subscription, including its actual state; it does not reactivate a canceled plan. Selecting a different handle creates a separate enrollment. After an interrupted request read the account and retry the same selection if needed. Never reassign references to other customers.
- In-memory Identity generates new user IDs after a restart. Sandbox records remain at Maxio, but a new demo identity is not the previous customer. Use persistent Identity and an isolated Maxio site for a durable installation. Before production use replace the reference app's public demo JWT signing key and seeded passwords, and use a managed secret store.

## Maxio contract

[Authentication](https://developers.maxio.com/http/getting-started/authentication) · [Site](https://github.com/maxio-com/ab-dotnet-sdk/blob/75cfa27875553be321a6a033c4b2b7bc2cad89ad/doc/controllers/sites.md#read-site) · [Family product listing](https://github.com/maxio-com/ab-dotnet-sdk/blob/75cfa27875553be321a6a033c4b2b7bc2cad89ad/doc/models/list-products-for-product-family-input.md) · [Customer creation, lookup and subscriptions](https://github.com/maxio-com/ab-dotnet-sdk/blob/75cfa27875553be321a6a033c4b2b7bc2cad89ad/doc/controllers/customers.md) · [Create subscription](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/create-subscription) · [Reference uniqueness](https://docs.maxio.com/configuration/importing/import-advanced-billing-subscriptions) · [Collection methods](https://docs.maxio.com/billing/invoicing/overview/understand-how-invoices-are-generated)
