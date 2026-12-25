# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscriptions

The subscription routes sit alongside the catalog and checkout; they don't create baskets or orders. Maxio Advanced Billing stores customers, subscriptions, prices, and billing state. The signup flow uses [remittance (invoice collection)](https://developers.maxio.com/http/advanced-billing-api/models/enumerations/collection-method) on Relationship Invoicing sites. It does not capture a card or claim that an invoice has been paid. Use a sandbox site for local verification.

### Local configuration

Run from the repository root in Bash. This imports the supplied credentials into **PublicApi user-secrets** over stdin, without printing values or passing them as command-line arguments. A new signing key replaces existing tokens; run this setup once per environment. The storefront can still use its cookie login. If you also use JWTs issued by the Web host for the PublicApi (for example, in Blazor Admin), configure the same private `Jwt:SigningKey` on both hosts and sign in again.

```bash
set -o pipefail
python -I - <<'PY' | dotnet user-secrets set --project src/PublicApi >/dev/null
import json, os, secrets
print(json.dumps({
    'Maxio:ApiKey': os.environ['MAXIO_API_KEY'],
    'Maxio:Subdomain': os.environ['MAXIO_SITE_SUBDOMAIN'],
    'Maxio:ProductFamilyHandle': os.environ['MAXIO_DEFAULT_PRODUCT_FAMILY'],
    'Jwt:SigningKey': secrets.token_urlsafe(48),
}))
PY
```

`Maxio:BaseUrl` is optional. If set, it replaces the derived `https://{subdomain}.chargify.com/` base address. Include the trailing `/` when pointing at a path prefix. Use HTTPS outside local test doubles. `MAXIO_ENVIRONMENT` identifies the supplied environment; the credentials and subdomain select the actual site. Outside local development, supply configuration through a secret store or deployment configuration, use a persistent Identity store, and remove or replace the reference app's seeded demo accounts before exposing billing. Billing refuses to start with the sample JWT key.

### Verify in Swagger

1. Run `dotnet dev-certs https --check --trust`. Start PublicApi on an assigned port:
   ```bash
   DOTNET_ROLL_FORWARD=Major ASPNETCORE_ENVIRONMENT=Development UseOnlyInMemoryDatabase=true \
     dotnet run --project src/PublicApi --no-launch-profile -- --urls "https://localhost:${APP_PORT_BLOCK_BASE:?Set your assigned base port}"
   ```
2. Open `https://localhost:<port>/swagger`. Call `POST /api/authenticate` with username `demouser@microsoft.com` and the sample `DEFAULT_PASSWORD` from [AuthorizationConstants.cs](../ApplicationCore/Constants/AuthorizationConstants.cs). Copy the token into Swagger's **Authorize** dialog as `Bearer <token>`. The storefront's cookie is not accepted.
3. Call `GET /api/subscription-plans`. Copy a `productHandle`. The result shows active plans in the configured family that don't require a card, with their site currency, recurring price in cents, and interval.
4. Call `POST /api/subscriptions` with, for example, `{"productHandle":"eshop-pro","firstName":"Sandbox","lastName":"Shopper"}`. First and last names are needed when creating a billing customer. The email and stable account ID come from the signed-in Identity account, not the request. A new signup returns `201` and the subscription ID, plan, recurring price, currency, state, and next billing attempt (`nextBillingDate`, which can be null when none is scheduled).
5. Submit the same handle again. It should return `200` and the same subscription ID. `GET /api/my-subscriptions` shows the current Maxio state for your account. A transient `pending` signup can settle between calls; refresh the account list to confirm.

Enrollment is idempotent per account and plan using Maxio's unique customer and subscription references. Replaying a signup for a canceled plan returns the existing subscription rather than creating a new charge. Cancellation, reactivation, and metered usage reporting aren't part of this API. With the in-memory database, restarting re-seeds demo accounts with new identities, so their old sandbox subscriptions won't appear under the new accounts.

