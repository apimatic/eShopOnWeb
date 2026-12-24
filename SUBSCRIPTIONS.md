# Subscription billing

Subscriptions run alongside orders. Only PublicApi calls Maxio. Web uses the signed-in Identity account to obtain a JWT server-side, so the browser receives neither the API key nor a billing customer ID. Subscribing starts a recurring **invoice** (remittance) subscription; it does not capture payment or change the basket.

## Local sandbox

1. Use the .NET 10 SDK and the installed `maxio-advanced-billing` plugin. The generated SDK is not on NuGet. `src/Infrastructure/Infrastructure.csproj` references the sibling marketplace checkout; on other machines and CI set the `MaxioSdkRoot` environment variable to the absolute **`sdk/dotnet`** directory of that plugin before building. No SDK source is vendored.
2. PublicApi reads `Maxio:ApiKey`, `Maxio:Subdomain` and `Maxio:ProductFamilyHandle` from .NET configuration. On this machine development user-secrets have already been populated. On a fresh machine, confirm `MAXIO_ENVIRONMENT` and the supplied site/key are for the sandbox, then import them without printing values (PowerShell):

   ```powershell
   @{
     'Maxio:ApiKey' = $env:MAXIO_API_KEY
     'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
     'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
   } | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
   ```

   `Maxio:BaseUrl` is optional. When provided it replaces the SDK base URL verbatim, including any path prefix. Only use a trusted HTTPS endpoint (HTTP permitted for loopback tests). It receives the Basic credential. Restart PublicApi after changing settings. The SDK has regional servers, not a sandbox switch; the selected site and credentials determine isolation.
3. From the repo root, in Git Bash:

   ```bash
   export DOTNET_ROLL_FORWARD=Major UseOnlyInMemoryDatabase=true
   unset ASPNETCORE_URLS  # inherited URLs trigger redirects in the test hosts
   dotnet build eShopOnWeb.sln
   dotnet test eShopOnWeb.sln --no-build
   dotnet run --project src/PublicApi --launch-profile PublicApi --no-build
   ```

   Tests use fake billing credentials and a stub transport. For the storefront, in a second terminal run `DOTNET_ROLL_FORWARD=Major UseOnlyInMemoryDatabase=true dotnet run --project src/Web --launch-profile Web --no-build`. These launch profiles use this workspace's assigned ports. Stop both with Ctrl+C before rebuilding.
4. Visit `https://localhost:55541/subscriptions`. Log in as `demouser@microsoft.com` with the demo password `Pass@word1`. Choose Pro, then refresh. Expect one plan with its recurring price, provider state and next billing date. The same page is in the account menu. Basic is a separate enrollment, not a change of plan.

## API check

Open `https://localhost:55543/swagger`. POST `/api/authenticate` with the demo `username` and `password`. In **Authorize**, enter `Bearer ` followed by the returned `token`. The storefront cookie alone will not work. All three routes require a bearer token, not an administrator role.

| Request | Expected result |
|---|---|
| `GET /api/subscription-plans` | `plans` with `productHandle`, `name`, `priceInCents`, `interval`, `intervalUnit`. Only eligible products from the configured family. `isTruncated` blocks enrollment when true. |
| `POST /api/subscriptions` | Send `{"productHandle":"<handle from plans>"}`. New: 201. Existing: 200 with the same subscription ID. In progress or uncertain: 202; check the account rather than assuming failure. A missing or unavailable handle returns 400 before either billing write. |
| `GET /api/my-subscriptions` | `subscriptions` for only this identity, plus `isPending`. Amounts are integer cents. `nextBillingDate` is the provider's next assessment, not a computed renewal; a missing date is null. `currentPeriodEndsAt` is separate. |

A confirmed signup refusal yields 422. Dependency problems yield sanitized 502/503/504 responses. No caller-supplied ID, email or price is used. Select the same product twice to check replay, then authenticate separately as the other demo account to check isolation.

## Persistence and recovery

`BillingClaims` in the existing catalog database coordinates one customer per Identity ID and one enrollment per identity/family/product. Distinct products are independent. The primary key is committed **before** dispatch. Maxio remains the source of pricing, status and dates. A background worker checks unresolved writes once a minute; the account endpoint also checks pending records. Recovery only reads and verifies ownership. Never delete a pending claim to force a retry: first confirm the outcome against the provider using the stored reference. Persistent ambiguity requires operator investigation. A pending customer alone does not authorize a later automatic enrollment.

In-memory hosts lose local claims and generate new demo Identity IDs on restart. Sandbox records are not deleted. For durable use, use shared persistent Identity and catalog databases and apply the `AddBillingClaims` migration; use the application's normal secret provider, replace the reference app's demo JWT signing key and demo accounts, and configure the appropriate invoicing site before any non-demo deployment. The SQL migration adds only the claims table and its index. No broker or new database service is required.
