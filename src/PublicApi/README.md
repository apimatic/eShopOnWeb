# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans in the configured product family |
| `POST /api/subscriptions` with `{"planHandle": "..."}` | Subscribe the caller. `201` when created, `200` with `alreadySubscribed: true` when they already have the plan |
| `GET /api/my-subscriptions` | The caller's subscriptions, newest first, including ended ones |

All three need a bearer token from `POST /api/authenticate`; the user always comes from the token.

### Configuration

| Key | Required | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | Secret. Keep it in user-secrets or the environment, never in a file here |
| `Maxio:Subdomain` | unless `BaseUrl` is set | The site's subdomain on chargify.com |
| `Maxio:ProductFamilyHandle` | yes | Its products are the plans on offer |
| `Maxio:BaseUrl` | no | Used as is instead of the subdomain address. EU-hosted sites need it: `https://<subdomain>.ebilling.maxio.com` |

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

User-secrets load only in the Development environment. Elsewhere use environment variables such as `Maxio__ApiKey`.
Without these settings the subscription endpoints return `503` and the rest of the API works normally.

### Behavior worth knowing

- **Nothing is stored locally.** Maxio is the system of record. Customers and subscriptions are found by references
  derived from the user name (`eshoponweb:<user name>` and `eshoponweb:<user name>:<plan>:<n>`). Maxio accepts each
  reference once per site, which is what stops double-clicks and retries from creating duplicates. Changing the
  format would disconnect existing users from their subscriptions.
- **One live subscription per plan.** Subscribing to a different plan adds a second subscription; it does not switch plans.
- **Subscriptions are invoiced** (Maxio's `remittance` collection), because no card is collected. Plans that require a
  payment method are listed with `requiresPaymentMethod: true` and refused with `422`.
