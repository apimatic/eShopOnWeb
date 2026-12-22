# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscription billing

`/api/subscription-plans`, `/api/subscriptions` and `/api/my-subscriptions` add recurring-subscription billing to the reference app with **Maxio (Advanced Billing)** as the billing system of record. The endpoints are JWT-authenticated and are built on `IMaxioSubscriptionService` (`src/Infrastructure/Maxio`).

### Configuration

Values are supplied through environment variables or .NET user-secrets and are never committed to source control. They bind from the `Maxio:` configuration section:

| Key | Environment variable | Purpose |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Maxio API key (HTTP Basic username; the password is `X`) |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Maxio site subdomain; the base URL is derived as `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Product family that contains the subscription plans |
| `Maxio:BaseUrl` | — | Optional override, used verbatim as the API base address |

Example (the secret store lives outside the repository):

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

### Behavior

- The caller's email (from the verified JWT) is stored as the Maxio customer `reference` — Maxio's documented mechanism for mapping application users to billing customers. Customer creation is idempotent (lookup by reference, then create; concurrent creators are reconciled).
- `POST /api/subscriptions` with `{"planHandle": "..."}` creates the subscription when the user has no current one for the plan (201). If they already have one, the existing subscription is returned (200) — double-click safe. Concurrent creators are reconciled through Maxio's unique subscription reference and its `uniqueness_token` duplicate prevention.
- Subscriptions are billed by invoice (`payment_collection_method: remittance`), because eShopOnWeb captures no payment details at signup. A deployment that captures cards (e.g. via Billing.js) could switch to `automatic`.
- `GET /api/my-subscriptions` lists every subscription of the caller, read straight from Maxio.

