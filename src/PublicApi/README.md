# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio)

Recurring plans live alongside the one-time cart/checkout flow. Maxio Advanced Billing is the system of record: nothing is stored locally, so enrollments survive a restart even with the in-memory database. All three endpoints require a bearer token from `POST /api/authenticate`.

| Endpoint | Result |
|---|---|
| `GET /api/subscription-plans` | The active plans in the configured product family |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | `201` when enrolled, `200` with the existing subscription when already enrolled in that plan |
| `GET /api/my-subscriptions` | The caller's subscriptions, including ended ones, newest first |

Errors: `400` missing plan handle, `401` not authenticated, `404` unknown plan, `409` the same request is still in progress, `422` the plan needs a payment method or Maxio refused, `502` Maxio rejected our credentials or answered unexpectedly, `503` Maxio is unavailable or billing is not configured.

### Configuration

| Key | Required | Notes |
|---|---|---|
| `Maxio:ApiKey` | yes | Secret. Never commit it |
| `Maxio:Subdomain` | unless `BaseUrl` is set | The API address becomes `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | yes | Products in this family are offered as plans |
| `Maxio:BaseUrl` | no | Used as is instead of the derived address, e.g. for a site hosted in the EU |

In development, keep them in user secrets (bash, run from this folder):

    dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
    dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
    dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"

Elsewhere, use environment variables such as `Maxio__ApiKey`, or your secret store. Without these settings the rest of the API still works.

### How duplicates are prevented

Each user maps to one customer through a reference derived from the user name, and each enrollment carries the reference `{customer}:{plan}:{n}`. Maxio enforces that both are unique, so of several simultaneous requests, even across servers, only one can create anything; the others look up and return its result. The same lookup recovers from a lost response. `n` only advances once an earlier subscription to the plan has ended, which lets a former subscriber return.

### Limitations

- No card is captured. Subscriptions are created for invoicing (`remittance`) and plans that require a payment method are refused.
- Holding several plans at once is allowed. Changing or canceling a plan is done in Maxio.
- The plan list is cached for one minute. Subscribing always checks the plan live.
