# Maxio subscription billing

The PublicApi subscription endpoints are separate from the basket and order flow. They require a PublicApi bearer token; a storefront cookie is not a bearer token. Maxio Advanced Billing is the source of plan and subscription data. The client is implemented against `maxio-spec/maxio/openapi.yaml` and its referenced schemas. The sandbox returned HTTP 201 for customer creation, although that operation documents HTTP 200; the client accepts successful 2xx responses and validates the documented customer response shape.

## Billing behavior

This integration does **not** collect a payment method or perform 3-D Secure. It creates subscriptions for invoice-based collection: `remittance` on Relationship Invoicing sites and `invoice` on legacy sites. The shopper must explicitly acknowledge invoice billing. A subscription may be `active` with a positive outstanding balance; active does not mean paid. The plan price is the recurring product price, not necessarily the total invoice. Additional charges, taxes, credits, and components can affect the actual amount due. A plan requiring a credit card is rejected before enrollment.

The configured family is listed by handle; IDs are not hard-coded. The API returns the site's default currency and plan prices in cents. It exposes setup and trial fields as provided by Maxio. Subscription responses include the actual recurring product price, currency, state, balance, collection method, regular next billing date (`current_period_ends_at`), and next assessment/retry date (`next_assessment_at`).

## Local setup and verification

1. Use a sandbox Maxio site. Set `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, and `MAXIO_DEFAULT_PRODUCT_FAMILY` in your shell, then store them outside the repository:

   ```bash
   dotnet user-secrets set 'Maxio:ApiKey' "$MAXIO_API_KEY" --project src/PublicApi/PublicApi.csproj
   dotnet user-secrets set 'Maxio:Subdomain' "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi/PublicApi.csproj
   dotnet user-secrets set 'Maxio:ProductFamilyHandle' "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi/PublicApi.csproj
   ```

   Configuration binds `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, and optional `Maxio:BaseUrl`. If a section value is absent, the three environment variable names above are used as fallbacks. A nonempty BaseUrl overrides the spec's `https://{site}.chargify.com` server; in production it must use HTTPS. `MAXIO_ENVIRONMENT` is not a base URL and is not used to construct the spec's server address. User secrets are loaded by the Development host.

2. Start PublicApi on an assigned HTTPS port, using the in-memory database for this demo:

   ```bash
   ASPNETCORE_ENVIRONMENT=Development UseOnlyInMemoryDatabase=true DOTNET_ROLL_FORWARD=Major \
     dotnet run --project src/PublicApi/PublicApi.csproj --launch-profile PublicApi
   ```

   Use the HTTPS URL printed at startup and open `/swagger`. The included launch profile uses `https://localhost:57503` on this machine. Trust the .NET development certificate if necessary.

3. In Swagger, call `POST /api/authenticate` with the seeded `demouser@microsoft.com` account and the demo password from `AuthorizationConstants.DEFAULT_PASSWORD`. Copy the returned token. Use **Authorize** with `Bearer ` followed by the token. Demo credentials and the development JWT key are not production credentials.
4. Call `GET /api/subscription-plans`. Review the plan, price, currency, and invoice-billing notice. Choose a returned handle.
5. Call `POST /api/subscriptions` with, for example, `{"productHandle":"eshop-pro","acknowledgeInvoiceBilling":true}`. Inspect the returned state, balance, currency, collection method, and next billing date. Calling it again for the same account and plan returns the existing subscription rather than creating another. A simultaneous request can return `202` while the first is running.
6. Call `GET /api/my-subscriptions` with the same token and verify the subscription. Another account only sees its own subscriptions. Stop the host when finished.

The in-memory databases, including Identity users and the idempotency ledger, are erased on restart. Web and PublicApi also have separate in-memory Identity stores, so authenticate with PublicApi itself; a token issued by the separately seeded Web host does not identify the same account. This demo cannot preserve customer/subscription mappings or duplicate protection across restarts. Do not use it for production or assume a restarted demo maps to the same Maxio customer.

## Production and reconciliation

- This reference app targets .NET 8, which is out of support. Upgrade to a supported .NET release and review remaining transitive dependency advisories before production deployment.
- Use a persistent SQL Server catalog database and apply the included EF Core migration. All instances processing the same accounts **must share the same database**. Do not remove or reset the operation table or change the configured site/base address without a migration/reconciliation plan. Keep Identity IDs stable. In-memory storage coordinates only within one process and is not durable.
- Supply a unique, cryptographically random `Jwt:SigningKey` of at least 32 UTF-8 bytes to both Web and PublicApi through a secret store. Set matching `Jwt:Issuer` and `Jwt:Audience` if overriding their defaults. Outside Development/Testing the hosts reject the public demo key and do not seed demo accounts. Existing demo accounts and previously issued tokens in deployed databases require separate review and rotation. Enforce HTTPS at the ingress and protect Maxio credentials and JWTs.
- Each account can create at most one subscription per Maxio product through this integration. Handles are used to select products; the product ID is resolved from Maxio at runtime for deduplication, so changing a handle alone does not allow a second enrollment. A catalog re-seed can assign a different product ID to the same handle: reconcile the ledger and existing Maxio subscriptions before serving new enrollment requests after a re-seed. The integration does not implement cancellation, resubscription, payment capture, metered usage, or coordination with external writers.
- The ledger claims an operation before sending a create request. If Maxio or the connection fails, or the process crashes, the request may already have succeeded. Such an operation remains `Started`; subsequent requests return `202` and **do not send another create**. Maxio's supplied spec does not promise subscription-reference uniqueness, idempotent create, or consistent lookup after a timeout, so an empty lookup or expired lease is not proof that retrying is safe. An operator must reconcile the recorded operation against Maxio and establish the outcome before making any manual correction. Do not delete `Started` rows to force a retry. The sanitized warning log contains the operation key; the deterministic subscription reference is `eshop-sub-` followed by the lowercase SHA-256 hex digest of that key. Customer references are `eshop-user-` followed by the lowercase SHA-256 hex digest of the stable Identity user ID. A known successful remote ID can be recorded as completed only after verification. This protects coordinated application requests, not independently created subscriptions from other integrations.
- The integration needs Maxio's site response to state whether Relationship Invoicing is enabled. If it is absent, it fails closed rather than guessing a collection mode. A returned `502` is sanitized; check server logs and the operation ledger. A `202` may mean either an in-flight request or an unresolved operation requiring reconciliation.
