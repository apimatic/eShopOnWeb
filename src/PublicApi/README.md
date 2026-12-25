# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscription billing

Subscription billing is separate from catalog checkout. All three subscription endpoints require the bearer token returned by `POST /api/authenticate`; a storefront cookie is not accepted. The API resolves the shopper from the token's Identity user ID and does not accept customer or user IDs from the request.

### Verify with the sandbox

1. From the repo root in Bash, load the provisioned sandbox settings into PublicApi user-secrets. Do not use live Maxio credentials for this walkthrough.

   ```bash
   dotnet user-secrets set 'Maxio:ApiKey' "$MAXIO_API_KEY" --project src/PublicApi
   dotnet user-secrets set 'Maxio:Subdomain' "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
   dotnet user-secrets set 'Maxio:ProductFamilyHandle' "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
   ```

   Leave `Maxio:BaseUrl` unset for the sandbox walkthrough; PublicApi derives `https://{site}.chargify.com` from `Maxio:Subdomain`. When an override is supplied, it replaces that base, including any path prefix. Use HTTPS for any real credentials. The environment label is not part of the Maxio server URL.

2. Run `dotnet dev-certs https --check --trust`, then start PublicApi using its assigned HTTPS port:

   ```bash
   UseOnlyInMemoryDatabase=true dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

3. Open `/swagger` on that HTTPS URL. Execute `POST /api/authenticate` with `{"username":"demouser@microsoft.com","password":"Pass@word1"}`. In **Authorize**, enter `Bearer ` followed by the returned `token`.
4. Execute `GET /api/subscription-plans`. The seeded sandbox lists `eshop-pro` and `basic-plan`. `priceInCents` is in cents and `currency` is the site's default currency.
5. Execute `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}` (or another handle from the list). Expect `201` with the plan, recurring base price in cents, currency, state, and `nextBillingDate` (Maxio's next regularly scheduled billing date, null if none). Repeat the same request after it finishes: expect `200` with the same subscription ID. A simultaneous request can get `409` while Maxio is still confirming the first one.
6. Execute `GET /api/my-subscriptions`. It returns the subscription as currently reported by Maxio. A different shopper with no subscriptions receives `[]`. Stop PublicApi when finished.

### Deployment and failure behavior

- Configure the `Maxio` section via your secret/configuration provider (or `Maxio__ApiKey`, `Maxio__Subdomain`, `Maxio__ProductFamilyHandle`, and optional `Maxio__BaseUrl`). Only non-archived plans that do not require a payment profile or shipping address are offered. This no-card flow uses Maxio Relationship Invoicing's `remittance` collection method: Maxio issues recurring invoices, not automatic card charges. Maxio requires customer names; the sample uses the account's email alias and `Shopper` because Identity does not store given and family names.
- Use a persistent Identity database and apply the `AddBillingEnrollments` identity migration. In-memory Identity loses user IDs and enrollment reservations on restart. A new in-memory run is a new sandbox shopper, not a way to recover an old subscription.
- Outside development/testing, billing requires a private `Authentication:SigningKey` of at least 32 bytes; use a cryptographically random value from your secret store. Configure the same key on PublicApi replicas and on Web if its Blazor token issuer is used. The legacy sample key cannot authorize billing. Development/testing with Maxio configured can use an ephemeral PublicApi key for the API-only walkthrough; sign in again after restarting. When running Web and PublicApi together with billing enabled, set the same private key on both so Web-issued tokens continue to work. Do not deploy the default demo accounts: remove or reset them if the existing database was previously seeded with public sample passwords.
- A database reservation admits only one subscription create attempt per Maxio API base, Identity user, and plan handle. Maxio documents unique customer references, but not idempotent subscription creation. The app therefore resolves retries by subscription reference and never replays an uncertain Maxio POST. If a `409` persists, reconcile the enrollment reference in the Identity database and Maxio before taking any administrative action; a lookup miss alone does not prove that no charge occurred. This flow does not implement cancellation, re-enrollment on the same plan after cancellation, or card capture.

