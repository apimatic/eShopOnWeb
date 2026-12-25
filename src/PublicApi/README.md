# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

Subscriptions use Maxio Advanced Billing independently of basket checkout. PublicApi reads the following settings from .NET configuration. The environment aliases are fallbacks when the corresponding section keys are absent.

| Setting | Source |
| --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` |
| `Maxio:BaseUrl` | Optional absolute API base, including any path prefix, instead of the subdomain URL. Use HTTPS except for loopback test servers. |

Target the sandbox for development. The API checks the site's test flag before offering plans or signing up in Development. Never put credentials in the repository. To populate Development user-secrets in a new checkout, run from the repository root in PowerShell:

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

### Verify via Swagger

1. Run `DOTNET_ROLL_FORWARD=Major UseOnlyInMemoryDatabase=true dotnet run --project src/PublicApi --launch-profile PublicApi` in Bash. Open `/swagger` on the printed HTTPS URL. Use the same running process for all steps: reseeding in memory creates new Identity user IDs.
2. Call `POST /api/authenticate` with `{"username":"demouser@microsoft.com","password":"Pass@word1"}`. In **Authorize**, enter `Bearer ` followed by the returned `token`. A storefront cookie alone is not sufficient.
3. `GET /api/subscription-plans` returns `plans` with handles, names, integer prices in cents, currency and billing intervals. Choose a handle, not a numeric ID. `GET /api/my-subscriptions` returns `{"subscriptions":[]}` for a new shopper.
4. `POST /api/subscriptions` with `{"productHandle":"<selected handle>"}` enrolls the caller. Inspect `subscription.plan`, `state` and `nextBillingAt` (nullable, with time-zone offset). This is invoice billing without card capture, not confirmation of payment. Different handles enroll independently; this is not a plan switch.
5. Repeat the same POST. Expect `201` on creation, then `200` with the same subscription ID. Read `GET /api/my-subscriptions` to confirm one entry. Missing handles return `400`; unavailable handles return `404` before any customer is created.

### Ownership, retries and tests

The JWT's Identity ID determines the Maxio [customer reference](https://ahshaikh.mintlify.app/api-reference/customers/read-customer-by-reference). No local billing table is needed. Account reads query [customer subscriptions](https://ahshaikh.mintlify.app/api-reference/customers/list-customer-subscriptions) and report the subscribed price, even after catalog price changes. Only [family products](https://ahshaikh.mintlify.app/api-reference/product-families/list-products-for-product-family) with handles and no required card are offered.

Signup checks for an existing non-terminal enrollment, serializes requests per shopper in-process and sends stable [uniqueness tokens](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention) across processes. After a conflict or timeout, check the account before retrying; a lost response does not mean the signup failed. The provider's duplicate window is 60 minutes. A provider throttle pauses requests for two minutes per process. Coordinate the four-call site concurrency budget when scaling out.

Run `env -u ASPNETCORE_URLS DOTNET_ROLL_FORWARD=Major UseOnlyInMemoryDatabase=true dotnet test eShopOnWeb.sln` in Bash. The billing tests exercise real JWT sign-in with an in-process HTTP handler instead of contacting a site.

