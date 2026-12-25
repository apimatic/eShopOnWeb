# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscription billing

Subscription billing is a separate JWT-authenticated flow; it does not use or change the basket, checkout, or order pipeline. Maxio owns the catalog, subscribed price, state and billing schedule. This flow uses invoice collection and does not collect payment details.

### Run and verify against the sandbox

1. Install the `maxio-advanced-billing` plugin and use a .NET 10 SDK. The app still targets .NET 8. Set `MaxioSdkRoot` to the plugin's **`sdk/dotnet`** directory if it is not in the workspace's sibling `marketplace/plugins` layout. The SDK is a source project reference; CI needs that same plugin source at build time. If the .NET 8 runtime is unavailable, set `DOTNET_ROLL_FORWARD=Major`.
2. Load the sandbox values into PublicApi user-secrets if not already loaded. Run in Git Bash with shell tracing off:

   ```bash
   dotnet user-secrets --project src/PublicApi set Maxio:ApiKey "$MAXIO_API_KEY"
   dotnet user-secrets --project src/PublicApi set Maxio:Subdomain "$MAXIO_SITE_SUBDOMAIN"
   dotnet user-secrets --project src/PublicApi set Maxio:ProductFamilyHandle "$MAXIO_DEFAULT_PRODUCT_FAMILY"
   ```

   `Maxio:BaseUrl` is optional; it replaces the subdomain-derived API base, including any path prefix. `MAXIO_ENVIRONMENT` is not a bindable Maxio option. In Development the SDK site response must identify a sandbox. A partially configured Maxio section fails startup; a deliberately absent section leaves existing commerce usable and billing returns 503.
3. Start a single in-memory PublicApi process on a port within your assigned block:

   ```bash
   dotnet dev-certs https --check --trust
   export UseOnlyInMemoryDatabase=true ASPNETCORE_ENVIRONMENT=Development
   export BASE="https://localhost:$((APP_PORT_BLOCK_BASE + 3))" # or another assigned port
   dotnet run --project src/PublicApi --no-launch-profile --urls "$BASE"
   ```

4. In another terminal, set `BASE` to the same URL. `POST /api/authenticate` with `{"username":"demouser@microsoft.com","password":"Pass@word1"}` (local seeded demo account only). Use the returned `token` in `Authorization: Bearer <token>` on every billing request. The storefront cookie is not a bearer token.
5. `GET /api/subscription-plans`, then `POST /api/subscriptions` with `{"planHandle":"eshop-pro"}` or another returned handle. A fresh enrollment returns **201** with the plan, recurring amount in cents, currency, state and next billing date. Repeating the same enrollment returns **200** with the same subscription, or **202** while Maxio has not confirmed it. Optional `firstName` and `lastName` apply to the first customer creation; the email and account identifier are taken from Identity, never the request body.
6. `GET /api/my-subscriptions` shows Maxio's current records for that shopper. Poll this read after a **202**. A response with `isComplete: false` reached the list safety cap. Unauthenticated requests return **401**. Signing in as a different shopper yields that shopper's account only.

### Production notes

- Feed the same `Maxio:` keys from a secret provider; restart PublicApi after rotation. Configure a private `Authentication:JwtSigningKey` of at least 32 bytes outside Development, replace or disable all seeded demo identities, and serve JWT endpoints over HTTPS. If the Web host issues bearer tokens for your deployment, configure the same signing key there.
- Use the existing durable Catalog and Identity databases, shared across API replicas, and apply the `AddBillingClaims` catalog migration. The claim is inserted before sending a write and is not a source of billing state. One claim is allowed per shopper/site customer and per shopper/site/plan signup. In-memory claims and Identity IDs vanish on restart and are sandbox-only.
- An uncertain write is reconciled by provider lookup immediately and on later same-plan requests; an unresolved reservation never authorizes another write. Investigate stuck reservations with Maxio before clearing any claim. Cancellation, plan switching, same-plan resubscription, card capture and metered usage are outside this flow.
- On the .NET 10 SDK, run `dotnet build eShopOnWeb.sln -p:WasmUseWebcil=false` to build the full solution (the property addresses the existing Blazor WebAssembly build). Run the focused suite with `dotnet test tests/PublicApiIntegrationTests -p:WasmUseWebcil=false --filter FullyQualifiedName~SubscriptionEndpointsTests`.

