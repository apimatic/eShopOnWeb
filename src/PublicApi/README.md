# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

PublicApi talks directly to Maxio Advanced Billing. The wire contract is `maxio-spec/maxio/openapi.yaml` and its referenced schemas. The cart and order flow are independent.

Use a **test site** with Relationship Invoicing. Enrollment uses `remittance`: Maxio invoices the customer, rather than attempting an automatic payment without a card. An active subscription does not mean the invoice has been paid.

| .NET configuration key | Environment fallback |
| --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` |
| `Maxio:BaseUrl` | Optional full API base override (`Maxio__BaseUrl`), including any path prefix. HTTPS or HTTP loopback only. |

The subdomain selects the site. `MAXIO_ENVIRONMENT` is not a separate API host selector. Do not check credentials into the repository. To populate PublicApi's development user-secrets from the environment, run from the repo root in PowerShell:

```powershell
@{
  'Maxio:ApiKey' = $env:MAXIO_API_KEY
  'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
  'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY
} | ConvertTo-Json | dotnet user-secrets set --project src/PublicApi
```

### Verify in the sandbox

1. Set `$env:UseOnlyInMemoryDatabase = 'true'` and `$env:DOTNET_ROLL_FORWARD = 'Major'`. Run `dotnet run --project src/PublicApi --launch-profile PublicApi`. Use the HTTPS address printed by that host, not the storefront.
2. Open `/swagger`. Call `POST /api/authenticate` with the seeded demo username and password from `AppIdentityDbContextSeed` and `AuthorizationConstants.DEFAULT_PASSWORD`. In **Authorize**, enter `Bearer ` followed by the returned token. The sign-in cookie alone is insufficient.
3. `GET /api/subscription-plans` returns `plans` from the configured family. Prices are in cents in the site's primary currency. Archived products, products without handles and products requiring a card are excluded.
4. `POST /api/subscriptions` with `{"productHandle":"<handle from plans>"}`. A new enrollment returns **201** and `subscription` with the plan, recurring price, currency, provider state and nullable `nextBillingDate` (`next_assessment_at`). Repeat for **200** with the same ID. The request cannot select a customer, price or billing state.
5. `GET /api/my-subscriptions` returns `subscriptions` read from Maxio, including historical states. Sign in as a different shopper to check isolation. A shopper without a customer gets an empty list; reads never create customers.

A missing/blank handle returns 400, an unavailable plan 404, a provider rejection 422, and billing service failures 502/503/504. Check the account after a timeout. There is no automatic retry of a billing write.

### Identity and idempotency

Maxio's customer `reference` is derived from the immutable Identity user ID, not an email or client-supplied field. Identity has no first and last names, so the integration sends a neutral display name and the account email. No local subscription table is needed. Use persistent Identity storage outside development: in-memory Identity creates new users with new IDs on restart, **not** new versions of the same shopper. Maxio sandbox records survive those restarts.

Enrollment is one subscription per user and product handle, even for a past subscription. This API does not reactivate or switch plans. Concurrent requests for a shopper are serialized within the process; the integration checks Maxio before writing, sends a deterministic subscription reference and reconciles ambiguous write results by reading the account. Use `dotnet test tests/PublicApiIntegrationTests` to exercise the endpoints with an isolated Maxio HTTP handler and no external billing writes.

