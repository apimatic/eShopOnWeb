# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Subscription billing (Maxio Advanced Billing)

Recurring plans, alongside (not replacing) the basket/checkout flow. Maxio is the only record of who is
subscribed to what; nothing is stored locally. The client is written against the OpenAPI specification in
`maxio-spec/`.

| Endpoint (JWT required) | Purpose | Success |
|---|---|---|
| `GET /api/subscription-plans` | Plans in the configured product family | 200 |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | Subscribe the caller | 201 created, 200 already subscribed |
| `GET /api/my-subscriptions` | The caller's subscriptions | 200 |

Errors: 400 missing `planHandle`, 401 no or unknown user, 404 unknown plan, 422 refused by Maxio or the
plan needs a card, 503 billing unreachable or misconfigured, 502 any other billing failure.

### Configuration

| Key | Notes |
|---|---|
| `Maxio:ApiKey` | Secret. Use user-secrets or a secret store (`Maxio__ApiKey`). |
| `Maxio:Subdomain` | Site subdomain; the API address is `https://{subdomain}.chargify.com`. |
| `Maxio:ProductFamilyHandle` | Product family whose products are offered as plans. |
| `Maxio:BaseUrl` | Optional. Used verbatim instead of the derived address (set it for EU-hosted sites). |

```bash
dotnet user-secrets --project src/PublicApi set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets --project src/PublicApi set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets --project src/PublicApi set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

### Behaviour to know about

- **One live subscription per user per plan.** Repeating a subscribe returns the existing one. A user may
  hold different plans; changing or cancelling a plan is not implemented here.
- **Invoice billing.** No card is captured, so subscriptions are created with
  `payment_collection_method: remittance`. Plans that require a payment method are refused.
- **Identity.** The Maxio customer `reference` is the lower-cased user name; the subscription `reference`
  is `{user}:{plan}:{n}`. Both are unique in Maxio, which stops duplicates across instances and restarts.
