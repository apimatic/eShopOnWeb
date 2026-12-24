# Subscription billing

Only PublicApi needs to run. Use a **test site** with relationship invoicing and products that allow signup without a payment method. Enrollment uses remittance: Maxio creates recurring invoices, not automatic card charges. This flow does not allocate components, collect cards, or create a basket or order.

## Local setup

In PowerShell at the repository root, import the supplied environment variables into PublicApi's development user secrets. The section keys take precedence over the corresponding raw environment variables. Do not put credentials in the repository.

```powershell
@{
    'Maxio:ApiKey' = $env:MAXIO_API_KEY
    'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
    'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi

$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

`Maxio:BaseUrl` (environment `Maxio__BaseUrl`) optionally replaces the entire subdomain-derived base URL, including any path prefix. Use HTTPS except for loopback testing. Only configure trusted addresses: the client sends the API key to that host.

## Try it

1. Open `/swagger` on the HTTPS URL printed by PublicApi. `POST /api/authenticate` with `{"username":"demouser@microsoft.com","password":"Pass@word1"}`. In **Authorize** enter `Bearer ` followed by the returned `token`. The storefront cookie isn't sufficient.
2. `GET /api/subscription-plans` lists `plans` with a handle, name, recurring price in cents and interval. Copy the desired plan's `handle`.
3. `POST /api/subscriptions` with `{"productHandle":"<copied handle>"}`. Expect `201` and a `subscription` with its Maxio ID, plan, subscribed price, currency, state and `nextBillingAt`. A repeat for the same plan returns `200` with the existing subscription. Another plan is a separate enrollment, not a plan change.
4. `GET /api/my-subscriptions` returns the shopper's subscriptions from Maxio. Dates include the UTC offset; the next assessment can be null. Check the account before retrying an unconfirmed request. A missing customer returns an empty list and does not create one.

The account link is a unique Maxio customer reference derived from the Identity user ID, not the email address. **Restarting the in-memory database creates new user IDs**; sandbox records remain in Maxio. Use a persistent Identity database to preserve the link. Use a fresh JWT after upgrading from a version without the ID claim.

Requests for the same shopper are serialized in-process. Across hosts, deterministic [uniqueness tokens](https://ahshaikh.mintlify.app/about-the-api/duplicate-prevention) protect writes during Maxio's 60-minute window. The service checks [customer subscriptions](https://ahshaikh.mintlify.app/api-reference/customers/list-customer-subscriptions) before enrolling and reconciles ambiguous writes by reading, not blindly retrying. Only canceled, expired or failed signups are eligible for a new enrollment. Rate limiting pauses outbound calls for two minutes per host.

`dotnet test tests/PublicApiIntegrationTests` exercises authentication, signup, account isolation and failure handling with an in-process HTTP substitute and no live billing calls.
