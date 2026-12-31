# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring plans sit alongside the one-time cart and checkout flow. Maxio is the system of record; nothing about subscriptions is stored locally. The API contract is the OpenAPI specification in `/maxio-spec`.

All three endpoints need a bearer token from `POST /api/authenticate`.

| Endpoint | Result |
| --- | --- |
| `GET /api/subscription-plans` | Products in the configured product family |
| `POST /api/subscriptions` with `{"planHandle":"..."}` | `201` when created, `200` when the shopper already has that plan |
| `GET /api/my-subscriptions` | The shopper's subscriptions, including ended ones |

### Configuration

| Key | Meaning |
| --- | --- |
| `Maxio:ApiKey` | API key (secret) |
| `Maxio:Subdomain` | Site subdomain; the base address is `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | Product family whose products are offered |
| `Maxio:BaseUrl` | Optional. Replaces the derived base address. Sites hosted in the EU must set it |

For local development, keep the values in user-secrets (from a POSIX shell at the repository root):

```sh
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

User-secrets load only in the `Development` environment. Elsewhere, use environment variables such as `Maxio__ApiKey`. Without these settings the application still starts, and the subscription endpoints answer `503`.

### Behaviour worth knowing

- **One customer per user.** The Maxio customer reference is `eshoponweb:{user name, lower-cased}`, so the link survives restarts.
- **One live subscription per plan.** Repeating a signup returns the existing subscription. Subscribing to a second plan adds a second subscription; changing plans is not implemented.
- **Invoiced, not charged.** No card is collected, so subscriptions use `remittance` collection and Maxio issues invoices. Plans that require a payment method are refused with `422`.
- **Errors.** `404` unknown plan, `422` refused by Maxio (its messages are passed on), `502` unexpected answer or refused credentials, `503` not configured or temporarily unavailable.
