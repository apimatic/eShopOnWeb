# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions, alongside the one-time basket checkout. Maxio is the system of record; nothing is stored locally.
The API contract is the OpenAPI specification in `maxio-spec/`.

| Endpoint (JWT required) | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans in the configured product family |
| `POST /api/subscriptions` with `{"planHandle":"..."}` | Subscribe the caller: `201` if created, `200` with `alreadySubscribed: true` if they already have the plan |
| `GET /api/my-subscriptions` | The caller's subscriptions: plan, price, state, next billing date |

### Configuration

| Key | Meaning |
| --- | --- |
| `Maxio:ApiKey` | Site API key (secret) |
| `Maxio:Subdomain` | Site subdomain; the API address is `https://{subdomain}.chargify.com` (US) |
| `Maxio:ProductFamilyHandle` | Product family whose products are offered as plans |
| `Maxio:BaseUrl` | Optional. Used as the API base address instead of the subdomain-derived one, e.g. for EU sites (`https://{subdomain}.ebilling.maxio.com`) |

Use user-secrets in development (`dotnet user-secrets set "Maxio:ApiKey" <key> --project src/PublicApi`) and
environment variables (`Maxio__ApiKey`, ...) elsewhere. Without these settings the rest of the API still works and the
endpoints above return `503`.

### Behaviour worth knowing

- The Maxio customer `reference` is the lower-cased user name. Changing a user name would start a new billing customer.
- Identity has no first/last name, which Maxio requires, so they are derived from the email address.
- No payment details are collected, so subscriptions are created with `payment_collection_method: remittance`
  (Maxio invoices the customer). Plans that require a payment method are listed but refused with `422`.
- Repeating a subscribe never duplicates: requests are serialised per user, Maxio is re-read before each write, and
  unique customer and subscription references cover races between several API instances.
- Changing or cancelling a plan, and metered usage, are not part of this API.
