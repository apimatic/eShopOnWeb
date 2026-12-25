# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Subscriptions are separate from the storefront basket and orders. All three subscription endpoints use PublicApi bearer tokens; the Web host's cookie does not authenticate these routes. Maxio owns the catalog and subscription state. PublicApi stores only the claims it needs to prevent concurrent or ambiguous enrollments from being re-sent.

### Run and verify against the sandbox

1. Install the .NET 10 SDK and the Maxio Advanced Billing plugin. The SDK is referenced from the plugin's installed source, not NuGet. The default path assumes `marketplace/plugins/maxio-advanced-billing` is next to the repository. If installed elsewhere, set the environment variable `MaxioSdkProject` to the absolute path of the plugin's `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` before restore/build (including in CI).
2. From the repository root in Bash, with shell tracing off, load the sandbox settings and start PublicApi. Its launch profile already uses the assigned ports in the prepared workspace.

   ```bash
   set +x
   dotnet user-secrets set 'Maxio:ApiKey' "$MAXIO_API_KEY" --project src/PublicApi >/dev/null
   dotnet user-secrets set 'Maxio:Subdomain' "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi >/dev/null
   dotnet user-secrets set 'Maxio:ProductFamilyHandle' "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi >/dev/null
   dotnet dev-certs https --check --trust
   dotnet build eShopOnWeb.sln
   env -u ASPNETCORE_URLS UseOnlyInMemoryDatabase=true dotnet test eShopOnWeb.sln --no-build
   UseOnlyInMemoryDatabase=true DOTNET_ROLL_FORWARD=Major dotnet run --project src/PublicApi --launch-profile PublicApi
   ```

   If using a custom listener on the prepared machine, choose a free port from your assigned block. The app verifies the configured Maxio subdomain and requires Maxio to report `test: true` outside Production. The optional `Maxio:BaseUrl` replaces the generated base URL without using the subdomain to build it. It must be a literal HTTPS URL (loopback HTTP is allowed for non-production test doubles). Omit the whole `Maxio` section to leave billing off; partial configuration fails startup.
3. Open `/swagger` on the **PublicApi HTTPS listener**. Call `POST /api/authenticate` with the seeded shopper (`demouser@microsoft.com`, `Pass@word1`) and enter `Bearer <token>` in Swagger's Authorize dialog. Without the token the subscription endpoints return `401`.
4. Call `GET /api/subscription-plans`. In the seeded sandbox, `eshop-pro` is `29900` USD cents per month and `basic-plan` is `2900`. Call `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}`. A handle outside the offered catalog is rejected. No payment details or shopper identifiers are accepted in the enrollment command.
5. Call `GET /api/my-subscriptions`. Verify the plan, subscribed price, Maxio state and next billing date. Repeat the same POST: a confirmed replay returns `200` and the same ID (new enrollment returns `201`). A request that cannot yet confirm an enrollment returns `202` with `status: pending`; check the account again after the `Retry-After` interval. A Maxio subscription that already has an ID can itself have state `pending` and no billing date yet. In-memory demo users and claims reset when the app stops; stop the local instance before starting another one.

### Deployment and operations

- For Production, supply the same `Maxio:` keys from a secret store, a private `Jwt:SigningKey` of at least 32 bytes, and the app's persistent catalog and identity databases. Do not leave the reference app's seeded demo credentials available in a real deployment. The `AddBillingClaims` SQL Server migration adds the claim table; it does not change the basket/order tables. Restart the process to pick up a rotated Maxio API key.
- The current flow sells one subscription per Identity user and plan handle; cancellation, plan changes, usage reporting and card capture are not part of this API. The billing worker only **reads** Maxio to settle uncertain outcomes. If a claim stays pending, inspect the provider and API logs before taking any corrective action; a lookup miss alone is not permission to send the charge again.
- Lists advertise `isTruncated` if a page limit is reached. Enrollment fails closed if it cannot validate the offer against the complete catalog. In-memory storage is for sandbox verification only and cannot protect an unresolved write across a process restart.

