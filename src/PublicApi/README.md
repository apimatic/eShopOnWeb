# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

An additive, JWT-authenticated capability; the Catalog → Basket → Order flow is untouched.
Maxio is the billing system of record. The SDK is referenced from the locally installed
`maxio-advanced-billing` plugin (`sdk/dotnet/.../MaxioAdvancedBilling.csproj`); a machine
without the plugin must re-point that project reference.

### Endpoints

| Endpoint | Auth | Purpose |
| --- | --- | --- |
| `GET /api/subscription-plans` | Bearer JWT | Plans offered by the configured product family (handle, name, price, interval). `mayBeTruncated` is true when the provider cap was hit. |
| `POST /api/subscriptions` | Bearer JWT | Find-or-create the Maxio customer for the token's user and enrol in a plan. Body: `{"planHandle":"<handle>"}`; omit the body/field to use the catalog-driven default (highest-priced plan that does not require a payment method). Returns plan, price, state and next billing date. Repeat calls with the same user + plan return the same subscription. |
| `GET /api/my-subscriptions` | Bearer JWT | Subscriptions for the token's user, read back from Maxio. |

User identity is taken only from the validated JWT: `ClaimTypes.Name` → `ApplicationUser.Id`.
The storefront cookie does not authenticate these endpoints.

### Configuration

Bind from `Maxio:` — `ApiKey`, `Subdomain`, `ProductFamilyHandle`, `BaseUrl` (optional verbatim
override; when set it replaces the subdomain-derived host). Credentials are supplied from
`MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN` and `MAXIO_DEFAULT_PRODUCT_FAMILY` into .NET user-secrets
for this project; no value is stored in the repository. `MAXIO_ENVIRONMENT` selects the `Us`
(default) or `Eu` server environment. Missing/blank required keys stop the host at startup.

### Local run and verification

1. Load the credentials into user-secrets (values come from the environment, never from files in this repo):
   `dotnet user-secrets set Maxio:ApiKey "$MAXIO_API_KEY" --project src/PublicApi/PublicApi.csproj`
   (repeat for `Maxio:Subdomain` and `Maxio:ProductFamilyHandle`).
2. Ensure `global.json` rolls forward to the installed SDK (`latestMajor`) and the dev cert is trusted: `dotnet dev-certs https --check --trust`.
3. Run only on ports inside your assigned block, with in-memory storage and one instance at a time:
   `UseOnlyInMemoryDatabase=true ASPNETCORE_ENVIRONMENT=Development DOTNET_ROLL_FORWARD=Major ASPNETCORE_URLS='https://localhost:<port>;http://localhost:<port+1>' dotnet run --project src/PublicApi/PublicApi.csproj`
   (the launch profile already uses ports inside the block). In-memory data is lost on restart;
   cross-restart dedup relies on the deterministic Maxio references.
4. Get a token: `curl -sS -X POST https://localhost:<port>/api/authenticate -H 'Content-Type: application/json' -d '{"username":"demouser@microsoft.com","password":"<demo password from AuthorizationConstants>"}'`.
5. Use `Authorization: Bearer <token>` for the three endpoints above; subscribe twice and confirm
   the same subscription id comes back and `GET /api/my-subscriptions` shows it.

