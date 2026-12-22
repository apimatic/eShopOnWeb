# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

`SubscriptionEndpoints/` adds recurring-subscription billing powered by [Maxio
Advanced Billing](https://www.maxio.com/product/advanced-billing) as the billing
system of record. It runs **parallel to** the existing one-time commerce flow
(Catalog → Basket → Order) and does not replace it. Maxio is queried live for
every operation — no subscription state is stored in the eShopOnWeb database —
so the flow keeps working across application restarts and database providers.

### Endpoints

All endpoints require a JWT bearer token obtained from `POST /api/authenticate`
(the caller's identity comes from the token's name claim).

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/subscription-plans` | Lists the subscribable plans (non-archived products) of the configured Maxio product family, with price, billing interval and handle. |
| POST | `/api/subscriptions` | Subscribes the authenticated shopper to a plan. Body: `{ "planHandle": "eshop-pro" }` (stable handle, preferred) or `{ "planId": 7126957 }` (numeric id — at least one is required; 400 otherwise). Returns `201` with the new subscription, or `200` with `alreadySubscribed: true` when the shopper already has a live subscription for that plan. |
| GET | `/api/my-subscriptions` | Lists all of the shopper's subscriptions in Maxio, including state (`active`, `canceled`, …) and next billing date (`nextBillingAt`). |

The subscribe flow:

1. resolves (or creates, idempotently) a Maxio **customer** keyed by the
   deterministic reference `eshop:{username}`;
2. checks for an existing non-terminal subscription to the same plan and, if
   found, returns it instead of creating a duplicate — a double-click can never
   produce two customers or two subscriptions (Maxio additionally enforces
   uniqueness of the subscription reference `eshop:{username}:{planHandle}`);
3. creates the subscription with the first charge deferred to the end of the
   first billing period (`next_billing_at`). The plans used for the demo do not
   require a payment method and this flow captures no card, so an immediate
   charge would be rejected by Maxio;
4. returns the plan, price, state and next billing date to the caller.

### Configuration

Settings are bound from the `Maxio:` configuration section (keys only — values
are never stored in this repository):

| Key | Source environment variable | Purpose |
|-----|------------------------------|---------|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Maxio API key (Basic auth username; Maxio's documented convention uses the literal password `x`). |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Site subdomain; the API base address is derived as `https://{Subdomain}.chargify.com`. |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Handle of the product family whose products are offered as plans. |
| `Maxio:BaseUrl` | — | Optional override: when set, used verbatim as the API base address instead of deriving one from the subdomain (e.g. for EU-hosted sites). |

For local development, load the credentials into .NET user-secrets (stored
outside the repository):

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

### Implementation notes

- `src/Infrastructure/Services/Maxio/` contains the integration:
  `MaxioOptions` (configuration), `MaxioClient` (plain-HTTP client for the Maxio
  Advanced Billing API — endpoints and payload shapes verified against the
  live API and the official SDK docs), and `MaxioSubscriptionService`
  (orchestration + idempotency).
- `Middleware/ExceptionMiddleware.cs` maps Maxio failures to meaningful HTTP
  statuses: plan-not-found → `404`, Maxio validation errors (`400`/`422`/`429`)
  are passed through, and authentication/upstream failures become `502`.
- Subscription states and the next-billing field follow Maxio's model
  (`state`, `next_assessment_at` → exposed as `nextBillingAt`).