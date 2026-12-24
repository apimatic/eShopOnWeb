# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing sandbox)

Subscriptions are separate from baskets and orders. Maxio owns the catalog, recurring invoices and subscription state. This is cardless signup: renewals are **invoiced**, not automatically charged. Signup refuses non-test sites.

### Run locally

From the repository root in PowerShell, with the sandbox variables available, import them once into the **PublicApi** development user-secrets store (outside the checkout):

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

These configuration keys take precedence over the corresponding raw environment variables. `Maxio:BaseUrl` is optional and replaces the entire derived site base, including any path prefix (HTTPS; HTTP only on loopback). Use a trusted destination: the client sends Basic credentials there. Never put credentials in appsettings or launch profiles.

```powershell
$env:DOTNET_ROLL_FORWARD = 'Major'
$env:UseOnlyInMemoryDatabase = 'true'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

1. Open `/swagger` on the **PublicApi HTTPS** URL printed at startup. POST `/api/authenticate` with the seeded shopper (`demouser@microsoft.com`, password from `AuthorizationConstants.DEFAULT_PASSWORD`). Copy `token` and enter `Bearer <token>` in **Authorize**. Cookies are not accepted.
2. GET `/api/subscription-plans` and choose a `plans[].handle`. Prices are in cents, with `currency`, `interval` and `intervalUnit`. Only non-archived products with handles in the configured family that do not require a card are offered.
3. POST `/api/subscriptions` with `{"productHandle":"<chosen handle>"}`. Expect **201** with `subscription.id`, `plan`, `state` and `nextBillingAt` (offset timestamp, nullable). Repeat for **200** with the same subscription. Different handles can be subscribed to independently.
4. GET `/api/my-subscriptions` for current Maxio data, including historical states. A shopper without a customer gets an empty list. Stop the host with Ctrl+C. In-memory Identity generates fresh user IDs on restart; it does **not** delete previously created sandbox records. Use a persistent Identity database for continuity.

The JWT's Identity ID is the unique customer reference. The email comes from Identity; since the app has no personal names, signup uses a neutral customer label. The API serializes signup per shopper locally, checks Maxio for existing enrollments, and sends deterministic [uniqueness tokens](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention) for cross-instance retries. Maxio's token window is 60 minutes. On a conflict or uncertain write the API reads back instead of blindly repeating it. On 409/502/503, check the account before retrying; the client pauses for two minutes on rate limiting.

`dotnet test tests/PublicApiIntegrationTests` exercises the endpoints with a simulated billing HTTP handler and no external writes. See [signup](https://ahshaikh.mintlify.app/core-concepts/subscription-signup) and [customer subscriptions](https://ahshaikh.mintlify.app/api-reference/customers/list-customer-subscriptions).

