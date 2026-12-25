# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio Advanced Billing subscriptions

These endpoints are independent of catalog items, baskets, and orders. All three require the PublicApi JWT, not the storefront cookie.

| Endpoint | What it does |
| --- | --- |
| `GET /api/subscription-plans` | Returns unarchived products from the configured Maxio family that don't require a card. Shows the default price in cents, site currency, and billing interval. |
| `POST /api/subscriptions` | Takes `{"planHandle":"<handle from the plans response>"}`. Returns `201` for a new subscription or `200` for an existing/reconciled one. Both return the Maxio subscription ID, plan, price, currency, state, and next billing date (if scheduled). |
| `GET /api/my-subscriptions` | Returns eShop-created subscriptions for the signed-in shopper, including their current state and next billing date from Maxio. Returns an empty list for a new shopper. |

### Configuration

Use .NET user-secrets for local development and your secret provider in deployed environments. The settings belong to **PublicApi**, except for the shared JWT key:

| Setting | Value |
| --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` |
| `Maxio:BaseUrl` | Optional full API base URL. When set, it replaces the derived `https://{subdomain}.chargify.com` address, including any path prefix. Use it for a regional endpoint if needed. |

`MAXIO_ENVIRONMENT` is not a `Maxio:` configuration key. In Development, the app verifies `site.test` in Maxio before any enrollment. Never use a live site for this walkthrough. With no Maxio key, the existing app still runs and billing endpoints return `503` to authenticated callers.

For deployment, set `Jwt:SigningKey` to a Base64-encoded random key of at least 32 bytes (required when billing is configured outside Development). If Web also issues JWTs for PublicApi, set the same key in both hosts. Set `SeedDemoUsers=false` on both hosts and remove any previously seeded demo accounts before connecting a live site. Use a persistent Identity store: references are derived from the immutable Identity user ID, so recreating users (including when restarting an in-memory demo) produces different references. Get a fresh JWT if you have one minted before the Identity ID claim was added.

### Verify on the sandbox

1. If setting up a fresh machine, load the three environment variables above into the corresponding PublicApi user-secrets. For example, from the repo root in Bash (values are passed via stdin, not stored in the repo):
   ```bash
   python -c 'import json, os; print(json.dumps({"Maxio:ApiKey":os.environ["MAXIO_API_KEY"],"Maxio:Subdomain":os.environ["MAXIO_SITE_SUBDOMAIN"],"Maxio:ProductFamilyHandle":os.environ["MAXIO_DEFAULT_PRODUCT_FAMILY"]}))' | dotnet user-secrets set --project src/PublicApi
   ```
2. Check the HTTPS dev certificate (`dotnet dev-certs https --check --trust`), then start the API on its assigned launch-profile ports:
   ```bash
   UseOnlyInMemoryDatabase=true DOTNET_ROLL_FORWARD=Major dotnet run --project src/PublicApi --launch-profile PublicApi
   ```
3. Open `/swagger` on the HTTPS address printed by PublicApi. Call `POST /api/authenticate` with `{"username":"demouser@microsoft.com","password":"Pass@word1"}`. Copy the returned token and use Swagger's **Authorize** button with `Bearer <token>`.
4. Call `GET /api/subscription-plans`. Choose the Pro or Basic plan and submit its handle to `POST /api/subscriptions` as `planHandle`. Check the plan, recurring price, state, and next billing date in the response. Submit the same request again; expect `200` and the same subscription ID, not a second signup.
5. Call `GET /api/my-subscriptions`. Confirm that the subscription appears only once. Authenticate as `admin@microsoft.com` with the demo password and repeat the list call to verify that the other account can't see it.

### Billing behavior

- Cardless enrollment uses Maxio invoice collection (`remittance` on Relationship Invoicing sites or `invoice` on legacy Statements sites). Signup is not a card charge or proof an invoice has been paid. Payment capture, metered usage reporting, and subscription changes/cancellation are not part of this flow.
- The same user can subscribe to different plans. For the same user and plan handle, POST always returns the same subscription, even if its state later changes. Maxio enforces unique customer and subscription references; the API checks those references after duplicate or ambiguous writes rather than blindly reissuing POST. Maxio is the billing system of record; there is no local subscription table to keep in sync.
- Contract references: [Maxio's SDK endpoint contracts](https://github.com/maxio-com/ab-php-sdk/tree/main/doc/controllers), [subscription creation and invoice examples](https://developers.maxio.com/http/advanced-billing-api/api-endpoints/subscriptions/create-subscription), and [subscription reference uniqueness](https://docs.maxio.com/configuration/importing/import-advanced-billing-subscriptions).

