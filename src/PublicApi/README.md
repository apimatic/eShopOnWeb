# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Maxio is the system of record for subscriptions; the application stores none of them. The client in
`Infrastructure/Billing/Maxio` is written against the OpenAPI specification in `maxio-spec/`.

| Endpoint (JWT bearer token required) | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans in the configured product family |
| `POST /api/subscriptions` with `{"planHandle":"..."}` | Subscribe: `201` when created, `200` when already subscribed |
| `GET /api/my-subscriptions` | The caller's subscriptions, including ended ones |

### Configuration

Keep the values out of the repository, for example in user-secrets:

```
dotnet user-secrets --project src/PublicApi set "Maxio:ApiKey" "<value>"
```

| Key | Required | Meaning |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | API key of the site |
| `Maxio:Subdomain` | unless `BaseUrl` is set | Site subdomain |
| `Maxio:ProductFamilyHandle` | yes | Product family whose products are offered as plans |
| `Maxio:BaseUrl` | no | API base address, used instead of the one derived from the subdomain |
| `Maxio:Environment` | no | `US` (default) or `EU` |

Without these settings the rest of the API still runs and the subscription endpoints answer `503`.

### Behaviour worth knowing

- No card is collected, so subscriptions are created with `payment_collection_method: remittance`
  (Maxio issues invoices). Automatic collection is refused when there is no payment method on file.
- The Maxio customer `reference` is the lower-cased eShopOnWeb user name. The subscription `reference`
  is `<user>:<plan>`, with `:2`, `:3`... after an earlier one has ended. Maxio enforces both as unique,
  which prevents duplicates even across several application instances.
- A shopper holds at most one current subscription per plan. Changing or cancelling a plan is not offered here.
