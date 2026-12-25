# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Recurring subscriptions (Maxio Advanced Billing)

The subscription API is separate from the storefront's catalog, basket, and checkout. It uses Maxio for the offer catalog and billing state, and the existing eShop catalog database for signup coordination only.

### Run the sandbox flow

1. Build with the .NET 10 SDK and the installed `maxio-advanced-billing` plugin. The project references the plugin SDK source, not a NuGet package. If the plugin isn't in the default sibling `marketplace/plugins` directory, set the `MaxioSdkProject` environment variable to the absolute path of the plugin's `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` before building.

   ```bash
   dotnet build eShopOnWeb.sln
   dotnet dev-certs https --check --trust
   ```

2. Use the assigned **sandbox** site and import settings into PublicApi user-secrets. Do not print or paste their values into source files. `MAXIO_ENVIRONMENT` identifies the supplied environment for the operator; the server checks the site's test flag in non-Production hosts.

   ```bash
   dotnet user-secrets set 'Maxio:ApiKey' "$MAXIO_API_KEY" --project src/PublicApi
   dotnet user-secrets set 'Maxio:Subdomain' "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
   dotnet user-secrets set 'Maxio:ProductFamilyHandle' "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
   ```

   `Maxio:BaseUrl` is optional; if supplied it replaces the templated SDK base URL verbatim. Use only a trusted HTTPS provider endpoint (local HTTP loopback is allowed in Development). Redirects are disabled. An absent `Maxio` section leaves billing disabled; if any Maxio option is configured, missing required settings stop startup.

3. Verify that the `PublicApi` launch profile's ports are in your assigned block, then start it (no Web host needed):

   ```bash
   UseOnlyInMemoryDatabase=true DOTNET_ROLL_FORWARD=Major dotnet run --project src/PublicApi --launch-profile PublicApi --no-build
   ```

4. At the profile's HTTPS URL, open `/swagger`. POST to `/api/authenticate` using the seeded Development account `demouser@microsoft.com` and the sample password `Pass@word1`. Use the response `token` as `Authorization: Bearer <token>` for all three billing routes. A storefront cookie or a legacy Web token is not enough.
5. GET `/api/subscription-plans`; for the seeded plans expect `eshop-pro` (29,900 USD cents/month) and `basic-plan` (2,900 USD cents/month). POST `{"planHandle":"eshop-pro"}` to `/api/subscriptions` twice. Expect one subscription ID: `201` for creation, `200` for a confirmed replay, or `202` with `Retry-After` while in progress. GET `/api/my-subscriptions` to see the provider's state, recurring amount and next billing date; if a signup is pending, poll this GET, not the POST. Authenticate as the other seeded user to verify account isolation. Stop PublicApi with Ctrl+C.

### Deployment and operations

- Set `Authentication:PublicApiSigningKey` to at least 32 random bytes encoded as Base64 in protected configuration, shared by PublicApi replicas. Development generates an ephemeral key if omitted. Production rejects the sample accounts on billing routes. Existing non-billing JWT clients retain their original validation path.
- Use the existing SQL Server databases in production, apply the `AddBillingClaims` catalog migration before serving traffic, and share the catalog DB across replicas. Local InMemory identities and claims are disposable; don't reset an in-memory host while a write is unresolved. Restart replicas to pick up rotated credentials.
- One subscription per shopper, configured family and plan is intentional, including canceled subscriptions; this API does not expose re-enrollment, cancellation, or payment capture. The service selects Maxio invoicing mode from the site's invoicing architecture, not from shopper input. Maxio returns the actual amount and schedule. Sites needing legal customer names should connect a trusted name source before deployment; this reference app supplies generic account labels for the SDK's required name fields.
- An ambiguous customer or subscription write leaves its claim pending. The in-process reconciler checks Maxio by the exact reference and, if customer setup completes, can finish an authorized enrollment that has not been sent. The reconciler never resends an uncertain write. If a claim remains pending, verify its exact reference and customer in the configured Maxio site; an ordinary lookup miss alone is not evidence that a timed-out write did not execute. Do not remove an unresolved dispatch fence on that basis.

Automated coverage uses a fake SDK HTTP transport, not sandbox credentials. On this environment `env -u ASPNETCORE_URLS UseOnlyInMemoryDatabase=true DOTNET_ROLL_FORWARD=Major dotnet test eShopOnWeb.sln` avoids launch-profile URLs leaking into `TestServer`.
