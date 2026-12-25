# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

These endpoints are independent of basket checkout. They use the Maxio Advanced Billing contract in `maxio-spec/maxio/openapi.yaml` and its referenced schemas. Use a **test site** for development. Subscribing creates a real sandbox subscription and invoice, not a card payment.

| PublicApi configuration | Environment fallback |
| --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` |
| `Maxio:BaseUrl` | Optional full API root (`Maxio__BaseUrl`), including any path prefix. Overrides subdomain resolution. |

Use PublicApi's .NET user-secrets in Development or a deployment secret store. Never put credentials in source or launch settings. The default is the OpenAPI `https://{site}.chargify.com` server. For a different hosting region (`MAXIO_ENVIRONMENT`), use the corresponding spec server as `Maxio:BaseUrl`. Only use a trusted override: it receives the API key. HTTPS is required except for a loopback test server.

### Verify with Swagger

1. From the repository root run `UseOnlyInMemoryDatabase=true dotnet run --project src/PublicApi --launch-profile PublicApi` in Git Bash. Open `/swagger` at the HTTPS address printed by PublicApi.
2. Execute `POST /api/authenticate` with the seeded demo account (`demouser@microsoft.com`, password from `AuthorizationConstants.DEFAULT_PASSWORD`). Click **Authorize** and enter `Bearer ` followed by the returned `token`. Use a fresh JWT with the Identity user ID claim, not a storefront cookie.
3. Execute `GET /api/subscription-plans`. Copy a `plans[].handle`. Prices are integer cents per `interval` / `intervalUnit` in the site's default currency. Only unarchived, addressable plans not requiring a card are offered.
4. Execute `POST /api/subscriptions` with `{"productHandle":"<copied handle>"}`. Expect `201` and a `subscription` with plan, currency, state and `nextBillingDate` (next assessment, falling back to period end; nullable). Repeat the request: expect `200` and the same ID. Unknown or unavailable plans return `400` before any write.
5. Execute `GET /api/my-subscriptions` to read live Maxio records. A shopper without a customer gets `{"subscriptions":[]}`. Sign in as the other seeded user to check isolation. Stop the server with Ctrl+C.

`dotnet test tests/PublicApiIntegrationTests` exercises the flow with a fake HTTP handler; no Maxio credentials or live API calls are needed.

### Behavior and deployment

- The API uses the JWT's immutable Identity ID to load the account, never a shopper-supplied customer ID or email. Maxio customer references are derived from that ID. Identity has no names, so the required customer name fields use a generic shopper label.
- Maxio owns pricing, state and dates. Enrollment uses `payment_collection_method: remittance` (Relationship Invoicing), so a positive balance is invoiced, not charged on signup. A `422` means Maxio rejected the request; `502/503/504` indicate a billing service problem. Check the account after an ambiguous result.
- Enrollment is once per shopper and plan, including replays of historical records. There is no cancellation, reactivation or plan-switch operation. The service serializes enrollment per customer, checks Maxio for existing records, and reconciles uncertain writes by reading, not blindly repeating a POST. SQL Server replicas coordinate through a transaction-owned application lock in the shared Identity DB. No new tables are needed.
- The in-memory provider is single-process only. Restarting reseeds new Identity IDs; **Maxio records remain** but those new accounts are not linked to them. Use persistent Identity storage and replace the reference app's demo credentials and JWT signing key before production.

