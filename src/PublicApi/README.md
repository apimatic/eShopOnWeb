# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions, alongside the one-time basket checkout. Maxio is the only store of customers and
subscriptions, so nothing is lost when the in-memory database restarts.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans (products) in the configured product family |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | Subscribe the caller. `201` when created, `200` with `alreadySubscribed: true` when they already hold that plan |
| `GET /api/my-subscriptions` | The caller's subscriptions: plan, price, state, next billing date |

All three need a bearer token from `POST /api/authenticate`.

### Configuration

Keep these in user-secrets or environment variables (`Maxio__ApiKey`, ...), never in `appsettings*.json`.

| Key | Meaning |
| --- | --- |
| `Maxio:ApiKey` | API key |
| `Maxio:Subdomain` | Site subdomain; the API address is `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | Product family whose products are offered |
| `Maxio:BaseUrl` | Optional. Used as the API address instead of the derived one (EU sites: `https://{subdomain}.ebilling.maxio.com`) |

```
dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi
```

Without them the rest of the API runs normally and the subscription endpoints answer `503`.

### Behaviour worth knowing

- **Invoiced, not auto-charged.** No card is collected, so subscriptions are created with
  `payment_collection_method: remittance`. Maxio issues invoices; nothing is charged automatically. Plans
  that require a payment method answer `422`. Legacy (non Relationship Invoicing) sites are not supported.
- **One subscription per user per plan.** Different plans are separate subscriptions; there is no plan change
  or cancellation endpoint.
- **Customer identity** is `eshop:<user name, lower case>`, stored as the Maxio customer reference. Renaming
  an account gives it a new Maxio customer.
- The customer's last name is sent as `eShopOnWeb`, since accounts have no name fields.
- No webhooks: state is read from Maxio on each request.
