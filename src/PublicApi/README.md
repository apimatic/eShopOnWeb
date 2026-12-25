# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Subscriptions are separate from Catalog, Basket, and Order. The API offers eligible recurring plans from a configured Maxio family, creates customers and subscriptions by stable references, and reads the shopper's subscription state from Maxio. It does not collect a payment method: eligible paid plans use Maxio's invoice collection mode for the site's invoicing architecture. Creating a subscription does not mean an invoice has been paid.

### Run and verify against the sandbox

1. Install the `maxio-advanced-billing` plugin and use the .NET 10 SDK. The project references the SDK in the plugin, not a NuGet substitute. If the plugin is not beside the checkout under `../marketplace/plugins`, set the `MaxioSdkProject` environment variable to the absolute path of the plugin's `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` before building.
2. In Git Bash, load the provided **sandbox** settings into .NET user-secrets (requires Python 3). Do not set `Maxio:BaseUrl` for the standard US sandbox; if required, set it separately as an exact API base URL.

   ```bash
   python -c 'import json, os; print(json.dumps({"Maxio:ApiKey": os.environ["MAXIO_API_KEY"], "Maxio:Subdomain": os.environ["MAXIO_SITE_SUBDOMAIN"], "Maxio:ProductFamilyHandle": os.environ["MAXIO_DEFAULT_PRODUCT_FAMILY"]}))' \
     | dotnet user-secrets --project src/PublicApi/PublicApi.csproj set >/dev/null
   dotnet dev-certs https --check --trust
   ```

3. Run only PublicApi on a free port in your allocation. Stop any earlier instance first.

   ```bash
   ASPNETCORE_ENVIRONMENT=Development UseOnlyInMemoryDatabase=true DOTNET_ROLL_FORWARD=Major \
     dotnet run --project src/PublicApi --no-launch-profile -- --urls "https://localhost:$APP_PORT_BLOCK_BASE"
   ```

4. Open `/swagger`. Call `POST /api/authenticate` as `demouser@microsoft.com` with the repository's development `AuthorizationConstants.DEFAULT_PASSWORD`. Use the response's `token` in Swagger **Authorize**, entered as `Bearer <token>`. A storefront cookie cannot authorize these routes.
5. Call `GET /api/subscription-plans`. The sandbox should include `eshop-pro` (29,900 USD cents/month) and `basic-plan` (2,900 USD cents/month). Send `{"planHandle":"eshop-pro"}` to `POST /api/subscriptions`. Expect `201` for a new enrollment, or `200` with the same subscription on replay. A `202` means the outcome is pending; refresh `GET /api/my-subscriptions` rather than starting another enrollment. Confirm the plan, price, state, and next billing date in that response. An unoffered handle returns `404` without creating a customer or subscription.

### Deployment notes

- No `Maxio` section leaves billing unavailable without disrupting existing commerce. A configured section must provide `Maxio:ApiKey`, `Maxio:ProductFamilyHandle`, and either `Maxio:Subdomain` or `Maxio:BaseUrl`. `MAXIO_ENVIRONMENT` describes the supplied sandbox's region; it is not an extra configuration key. A configured base URL is passed to the plugin unchanged. Development checks Maxio's test-site marker before browsing or writing. Rotate credentials in the secret store and restart PublicApi.
- Outside Development, use the existing SQL Server catalog database and apply the `AddBillingClaims` migration. Set `Jwt:SigningKey` to a strong deployment secret of at least 32 bytes (also configure it on Web if using its existing JWT-based Blazor client). Development uses a process-local signing key when billing is configured and no JWT key is provided; log in again after restarting. Sample accounts cannot use billing outside Development.
- A database primary key blocks duplicate writes across instances. If a write loses its response, the API reconciles by stable reference immediately and on later account reads/replays. It never resends a write of unknown outcome. If polling stays pending, an operator should inspect the exact reference in Maxio before resolving the claim; only a conclusively uncommitted write may have its claim removed. `isPartial` means a paged view was cut short and must not be treated as exhaustive.
- In-memory mode is a single-process demo only: confirmed Maxio records remain readable after a clean restart for the seeded shopper, but unresolved local claims do not survive. Do not resume writes after an unclean demo restart until in-flight outcomes have been checked in Maxio.

