# Maxio billing plan (as built)

SDK: `marketplace/plugins/maxio/sdk/dotnet` (project reference from `src/PublicApi`; local to machines with the plugin installed).
Settings: `Maxio:ApiKey|Subdomain|Environment|BaseUrl`, validated at startup (`Billing/MaxioSettings.cs`); secrets live in .NET user-secrets only.

## Mapping
| Feature | Maxio operation(s) | Source |
| --- | --- | --- |
| Plans | `Products.ListProducts` (paged, 200/page; archived and handle-less excluded) | map/operations/Products.md |
| Subscribe | `Customers.ReadCustomerByReference` / `CreateCustomer` (reference = JWT user name), `Subscriptions.CreateSubscription` (remittance, no card) | Customers.md, Subscriptions.md |
| Page | `Subscriptions.ReadSubscription`; `paid` = `balance_in_cents <= 0` | Subscriptions.md |
| Pause/Resume | `SubscriptionStatus.PauseSubscription` / `ResumeSubscription` | SubscriptionStatus.md |
| Cancel/Restart | `CancelSubscription` / `ReactivateSubscription` | SubscriptionStatus.md |
| Switch | `SubscriptionProducts.MigrateSubscriptionProduct` (active/trialing); `Subscriptions.UpdateSubscription` product change (any other state, e.g. cancelled) | SubscriptionProducts.md |
| Usage for a day | `SubscriptionComponents.ListSubscriptionComponents` (metered only) + `ListUsages` (since/until widened a day, filtered by recorded local date) | SubscriptionComponents.md |
| New plan | `ProductFamilies` (one family per catalog brand, handle `brand-{id}`) + `Products.CreateProduct` | ProductFamilies.md, Products.md |
| Currency price | `ProductPricePoints.CreateProductCurrencyPrices` on the plan's default price point | ProductPricePoints.md |
| Next billing date | `Subscriptions.UpdateSubscription.NextBillingAt` (noon at the site's offset) | Subscriptions.md |

## CROSS-OPERATION INVARIANTS
| Invariant | Operations | Enforced where |
| --- | --- | --- |
| a plan handle accepted by subscribe/switch must be one the plans list returns | `CreateSubscription`/`Migrate`/`Update` <- `ListProducts` | `BillingService.RequirePlanAsync`, before the write |
| a plan's brand must be a catalog brand | `CreateProduct` <- catalog `IReadRepository<CatalogBrand>` | `BillingService.CreatePlanAsync` |
| a subscription id acted on by a shopper must belong to them | all shopper writes <- `ReadSubscription.Customer.Reference` | `BillingService.LoadOwnedAsync` (404 otherwise) |

## Decisions (YOUR CALL, settled)
- Ownership failures answer 404, not 403 (do not reveal other shoppers' ids): `LoadOwnedAsync`.
- Errors: `BillingException` -> `ExceptionMiddleware`; Maxio 404->404, 400/422->422 with Maxio's reason, 409->409, 429->503, others/transport->502.
- Duplicate prevention: customer creation re-reads after a failed create (`CreateCustomerAsync`, `EnsureFamilyAsync`); subscribing twice to the same plan is allowed (several subscriptions are permitted). No store of our own exists for a claim.
- Unknown outcome on timeout/connection loss: 502 telling the caller to check the subscription before retrying (`BillingException.FromMaxio`); SDK retries only idempotent verbs by default.
- Pause within 24h of next billing refused (409) before calling Maxio.
- Cancelled subscription switched with `UpdateSubscription`: it moves to the new plan and stays cancelled until restarted.
- Currency price: SDK field is `int`, so only whole numbers are accepted (400 otherwise). UNVERIFIED: the sandbox site defines no non-primary currency, so the success path could not be exercised; Maxio's 422 reason is passed through.
- Timeout: SDK `Timeout` = 30s per attempt.
- Logging: no request bodies logged (SDK default), logger factory from the host.
