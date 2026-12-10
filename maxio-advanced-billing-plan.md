# Maxio Advanced Billing plan: eShopOnWeb subscription billing (src/PublicApi)

Maxio is the billing system of record; the app keeps NO copy of subscriptions or plans. The only local state is a claim table (`MaxioOperationClaim`).
SDK root (plugin-relative): `sdk/dotnet/`; map `sdk/dotnet/sdk-map.md` + `map/operations/*.md`. Admin role = `BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS`; the JWT carries only `ClaimTypes.Name` and role claims.

## 1. Scope & sequence (as implemented)

0. Plumbing: `Maxio/MaxioSettings.cs` binds `Maxio:ApiKey|Subdomain|Environment|BaseUrl`, validates on start, registers one SDK client and the scoped `MaxioGateway`. Credentials were loaded into user-secrets from the env vars `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, `MAXIO_ENVIRONMENT`; no value is in the repo.
1. GET /api/plans: `Products.ListProducts` (hand-paged), keep non-archived products whose family handle starts `eshop-brand-`.
2. POST /api/subscriptions: plan check -> `ReadCustomerByReference`/`CreateCustomer` -> `ListCustomerSubscriptions` (same plan twice: 409) -> `Sites.ReadSite` -> `CreateSubscription` (no payment profile; `Remittance` on Relationship Invoicing sites, else `Invoice`).
3. GET /api/subscriptions/{id}: ownership -> `ReadSubscription`; `paid = BalanceInCents <= 0`; missing balance -> 502.
4. pause/resume: `SubscriptionStatus.PauseSubscription` (hold) / `ResumeSubscription`, state gated.
5. cancel/restart: `CancelSubscription` (immediate) / `ReactivateSubscription` with `PreserveBalance = true`.
6. switch: Active/Trialing -> `MigrateSubscriptionProduct` (`PreservePeriod = true`); Canceled -> `UpdateSubscription(ProductHandle)` then `ReactivateSubscription`; re-read must show non-canceled on the new plan.
7. usage: `ListSubscriptionComponents` (metered) -> `ListUsages` (D to D+1, paged to an empty page, filtered to day D by each record's own offset, decimal sum; page cap -> 503, never a partial total).
8. POST /api/admin/plans: brand validated against `IReadRepository<CatalogBrand>`; brand = product family `eshop-brand-{CatalogBrand.Id}` (`ListProductFamilies` / `CreateProductFamily`); `Products.CreateProduct`.
9. POST /api/admin/plans/{planId}/currency-prices: offered-plan check -> `ReadSite` (currency must be non-primary site currency) -> default price point; if it uses the site exchange rate, `CreateProductPricePoint` (fixed) + `PromoteProductPricePointToDefault` -> `Create/UpdateProductCurrencyPrices` -> read-back.
10. PUT /api/admin/subscriptions/{id}/next-billing-date: `UpdateSubscription.NextBillingAt` only (noon site zone), verified by re-read; not `SubscriptionRenewals`.

## 2. CONTRACT SHEET (condensed; each row read from the map page / source file named)

> WARNING: signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter, built with an object initializer using the record's own property names, never flat arguments.
> WARNING: every SDK type is written fully-qualified with the namespace its source path implies, from the path the map gives for THAT type.

All throw. Case A = `ApiException<{Op}Error>`; Case B = `ApiException<RawError>`.

| Operation | Request record / body | Reads | Error | Pagination | Source |
| --- | --- | --- | --- | --- | --- |
| `Products.ListProducts` | `ListProductsRequest{Page,PerPage<=200}` | `ProductResponse.Product{Id,Handle,Name,PriceInCents,ArchivedAt,ProductFamily,DefaultProductPricePointId}` | B | manual, empty page = end | map/operations/Products.md |
| `Products.ReadProduct`/`ReadProductByHandle` | `ProductId` / `ApiHandle` | `.Product` | B | none | Products.md |
| `Products.CreateProduct` | `ProductFamilyId` (handle: prefix ok), `Body.Product{Name,Description,PriceInCents,Interval,IntervalUnit req; Handle,RequireCreditCard}` | `.Product` | A `TryGetErrorListResponse1` | none | Products.md |
| `ProductFamilies.ListProductFamilies` | all optional | `.ProductFamily{Id,Handle,Name}` | B | none | ProductFamilies.md (`ReadProductFamily` takes only an int id, unused) |
| `ProductFamilies.CreateProductFamily` | `Body.ProductFamily{Name req,Handle}` | `.ProductFamily` | A `TryGetErrorListResponse1` | none | ProductFamilies.md |
| `ProductPricePoints.ReadProductPricePoint` | `ProductId, PricePointId (AnyOf ints), CurrencyPrices` | `.PricePoint{Id,UseSiteExchangeRate,CurrencyPrices[{Id,Currency,Price:double}]}` | B | none | ProductPricePoints.md |
| `ProductPricePoints.CreateProductPricePoint` | `ProductId`, `Body.PricePoint{Name,PriceInCents,Interval,IntervalUnit req; Handle,UseSiteExchangeRate}` | `.PricePoint.Id` | A `TryGetProductPricePointErrorResponse1` | none | ProductPricePoints.md |
| `ProductPricePoints.PromoteProductPricePointToDefault` | `ProductId:int, PricePointId:int` | product | B | none | ProductPricePoints.md |
| `ProductPricePoints.CreateProductCurrencyPrices` | `ProductPricePointId`, `Body.CurrencyPrices[{Currency,Price:int,Role}]` | list | A `TryGetErrorArrayMapResponse1` | none | ProductPricePoints.md |
| `ProductPricePoints.UpdateProductCurrencyPrices` | `ProductPricePointId`, `Body.CurrencyPrices[{Id:int,Price:double}]` | list | A `TryGetErrorArrayMapResponse1` | none | ProductPricePoints.md |
| `Sites.ReadSite` | none | `.Site{Currency,NonPrimaryCurrencies,RelationshipInvoicingEnabled,Test}` | B | none | Sites.md |
| `Customers.ReadCustomerByReference` | `Reference` | `.Customer.Id` (404 = absent) | B | none | Customers.md |
| `Customers.CreateCustomer` | `Body.Customer{FirstName,LastName,Email req; Reference}` | `.Customer.Id` | A `TryGetCustomerErrorResponse1` | none | Customers.md |
| `Customers.ListCustomerSubscriptions` | `CustomerId` | `.Subscription` per item | B | none declared | Customers.md |
| `Subscriptions.CreateSubscription` | `Body.Subscription{ProductHandle,CustomerId,PaymentCollectionMethod,Reference}` | `.Subscription.Id` | A `TryGetErrorListResponse1` | none | Subscriptions.md |
| `Subscriptions.FindSubscription` | `Reference` | `.Subscription.Id` | A `TryGetNoContent` 404 | none | Subscriptions.md |
| `Subscriptions.ReadSubscription` | `SubscriptionId` | `.Subscription{Id,State,BalanceInCents,CurrentPeriodEndsAt,NextAssessmentAt,Product,Customer.Reference}` | B | none | Subscriptions.md |
| `Subscriptions.UpdateSubscription` | `SubscriptionId`, `Body.Subscription{NextBillingAt,ProductHandle}` | `.Subscription` | A `TryGetErrorListResponse1` | none | Subscriptions.md |
| `SubscriptionStatus.Pause/Resume/Cancel/ReactivateSubscription` | `SubscriptionId` (+ `Body.PreserveBalance` for reactivate) | `.Subscription.State` | A (`TryGetErrorListResponse1`; cancel also `TryGetNoContent`, `TryGetCancelSubscriptionErrorResponse`) | none | SubscriptionStatus.md |
| `SubscriptionProducts.MigrateSubscriptionProduct` | `SubscriptionId`, `Body.Migration{ProductHandle,PreservePeriod}` | `.Subscription` | A `TryGetErrorListResponse1` | none | SubscriptionProducts.md |
| `SubscriptionComponents.ListSubscriptionComponents` | `SubscriptionId` | `.Component{ComponentId,Kind,Name}` | B | none declared | SubscriptionComponents.md |
| `SubscriptionComponents.ListUsages` | `SubscriptionIdOrReference, ComponentId (AnyOf ints), SinceDate, UntilDate (date only on the wire), Page, PerPage` | `.Usage{CreatedAt,Quantity (AnyOf int/string)}` | B | manual, empty page = end | SubscriptionComponents.md |

Client: `MaxioAdvancedBilling.MaxioAdvancedBillingClient`; `options.BasicAuth = BasicAuthCredentials{Username = Maxio:ApiKey, Password = "x"}`; server group `Production` (`Us` `https://{site}.chargify.com`, `Eu` `https://{site}.ebilling.maxio.com`); `Maxio:BaseUrl` assigned verbatim to the selected environment's `BaseUrl`, else `Site = Maxio:Subdomain`. The SDK declares no sandbox environment.

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| I1/I2: subscribe/switch `planHandle` must be a plan the plans list offers | `CreateSubscription`/`MigrateSubscriptionProduct`/`UpdateSubscription` <- `ListProducts` | `MaxioGateway.EnsureOffered`, before the claim and any write; a cut-short read refuses (503) |
| I3: `subscriptionId` in shopper routes is the caller's own | subscription routes <- `ReadCustomerByReference` + `ListCustomerSubscriptions` | `MaxioGateway.RequireOwned`; otherwise 404 |
| I4: staff next-billing-date subscription was created by this app | `UpdateSubscription` <- `ReadSubscription` (`Customer.Reference` prefix `eshop-user:`) | `MaxioGateway.SetNextBillingDate` |
| I5: plan brand is a catalog brand | `CreateProductFamily`/`CreateProduct` <- `IReadRepository<CatalogBrand>.ListAsync` | `MaxioGateway.CreatePlan` |
| I6: currency-price `planId` is an offered plan | `*CurrencyPrices` <- `ListProducts` | `MaxioGateway.SetCurrencyPrice` via `EnsureOffered` |
| I7: currency is a configured non-primary site currency | `*CurrencyPrices` <- `ReadSite` | `MaxioGateway.SetCurrencyPrice` |

## 3. Trap notes

Hazards handled in code: environment vs server option timing, Case A vs B catches, `ResponseDeserializationException`, PUT/DELETE retries, hand-paged lists, date-only wire dates, int/string quantity union.

## 4. REQUIRED READING (loaded before coding)

`maxio:dotnet-client-initialization`, `maxio:dotnet-authentication`, `maxio:dotnet-calling-endpoints`, `maxio:dotnet-models`, `maxio:dotnet-error-handling`, `maxio:dotnet-configuration-resilience`. `maxio:dotnet-testing` was not needed: the tests hit the real sandbox, with no stub seam.

Hazard (verbatim): a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`). (`MaxioGateway.Translate` catches it.)

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Bound from `Maxio:` in code; `MaxioSettings.Validate` + `ValidateOnStart` + the first-resolution check refuse to start on a blank ApiKey, blank Subdomain without BaseUrl, or an unknown Environment. Password is the constant `x`. |
| 2 | Secret sourcing & rotation | user-secrets in dev/test (existing `UserSecretsId`), any config provider in deployment. Options are built once at first client resolution; rotation needs a restart. |
| 3 | Total timeout budget | 10 s per attempt, 40 s per request via one linked `CancellationTokenSource` in `MaxioGateway` shared by every call in a handler; over budget -> 504. |
| 4 | Write-retry ownership | Writes pass `RequestOptions{MaxRetries = 0}`; reads keep `MaxRetries = 2`. |
| 5 | Idempotency & ambiguous writes | No record carries a caller key; real keys are customer `Reference`, subscription `Reference` (GUID, `FindSubscription`), product/family/price-point handles. Lifecycle writes: claim + state gate + re-read. |
| 6 | Observability | SDK logger via DI; the gateway logs the exception type and the Maxio HTTP status, never bodies. |
| 7 | Sensitive data | Customer email is sent; no card data ever. `LogRequestBody` stays off. |
| 8 | Environment selection | Group `Production` only (`Ebb` unused). Sandbox isolation = sandbox site + key; `Maxio:Environment` us/sandbox/test/production -> Us, eu -> Eu; for sandbox/test the gateway refuses writes unless `Site.Test` is true. `Maxio:BaseUrl` overrides verbatim. |
| 9 | Duplicate prevention | DUPLICATE CLAIMS below. |
| 10 | Partial results | PAGED READS below. |
| 11 | Unknown outcomes | UNKNOWN OUTCOMES below. |

**DUPLICATE CLAIMS** — store `MaxioOperationClaim` in `CatalogContext` (composite PK `Operation`+`Key`; migration `20261210000000_AddMaxioOperationClaims`). Order: claim -> SDK call -> release (kept as `Unknown` when unsettled); a stale in-flight claim expires after 10 min. Rejection is caught in `MaxioGateway.Claim` (existing row or `DbUpdateException` -> 409).

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| Customer (`CreateCustomer`) key `{reference}` | `MaxioOperationClaim` | PK | `MaxioGateway.Claim` | `Claim` (via `Write`) then `CreateCustomer` inside `EnsureCustomer` |
| Subscribe key `{reference}:{planHandle}` | same | same | same | `Claim` then `CreateSubscription` inside `Subscribe` |
| Brand family key `{familyHandle}` | same | same | same | `Claim` then `CreateProductFamily` inside `CreatePlan` |
| Plan key `{productHandle}` | same | same | same | `Claim` then `CreateProduct` inside `CreatePlan` |
| Fixed price point + promote key `{planId}` | same | same | same | `Claim` then `CreateProductPricePoint`/`PromoteProductPricePointToDefault` inside `SetCurrencyPrice` |
| Currency prices key `{planId}:{currency}` | same | same | same | `Claim` then `Create/UpdateProductCurrencyPrices` inside `SetCurrencyPrice` |
| Pause / Resume / Cancel / Restart key `sub:{id}` (shared per subscription) | same | same | same | `Claim` then the status call inside `Lifecycle` (`Pause`, `Resume`, `Cancel`, `Restart`) |
| Switch key `sub:{id}` | same | same | same | `Claim` then `MigrateSubscriptionProduct` or `UpdateSubscription`+`ReactivateSubscription` inside `Switch` |
| Next billing date key `sub:{id}` | same | same | same | `Claim` then `UpdateSubscription` inside `SetNextBillingDate` |

**PAGED READS**

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProducts` (plans, I1/I2/I6) | page cap 50 x 200 | `complete: false` on the GET /api/plans body; the invariant checks refuse with 503 | `MaxioGateway.ListAllProducts` -> `ListPlans`, `EnsureOffered` |
| `ListUsages` | page cap 500 x 200 | never a partial total: 503 with a reason | `MaxioGateway.Usage` |
| `ListCustomerSubscriptions`, `ListSubscriptionComponents` | none declared (UNVERIFIED server-side cap) | treated as complete | `MaxioGateway.CustomerSubscriptions`, `Usage` |

**UNKNOWN OUTCOMES** — every write goes through `MaxioGateway.Write`: on `SdkConnectionException`/`SdkTimeoutException` its `confirm` delegate re-reads Maxio; if that cannot settle it the claim is kept as `Unknown` and the caller gets 503 "outcome is unknown".

| Write | Re-read with | Reference | Where in the code | Test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference` | customer reference | `Write` catch; confirm in `EnsureCustomer` | none: a transport failure cannot be injected without stubbing Maxio |
| `CreateSubscription` | `FindSubscription` | subscription `Reference` GUID | `Write` catch; confirm in `Subscribe` | none |
| `CreateProductFamily` / `CreateProduct` | `ListProductFamilies` / `ReadProductByHandle` | handle | `Write` catch in `CreatePlan` | none |
| price point / promote | `ReadProduct` | default price point id changed | `Write` catch in `SetCurrencyPrice` | none |
| currency prices | `ReadProductPricePoint` | currency + price | `Write` catch in `SetCurrencyPrice` | none |
| pause/resume/cancel/restart/switch/next billing date | `ReadSubscription` | subscription id + expected state/plan/date | `Write` catch; `done` predicate in `Lifecycle`/`Switch`/`SetNextBillingDate` | none |

## 6. Assumptions & decisions made (none left open)

1. No card at signup: `Remittance` (Relationship Invoicing sites) else `Invoice`; the sandbox accepted it (`MaxioGateway.Subscribe`).
2. Identity: Maxio customer reference `eshop-user:` + lower-cased JWT name; first name = part before `@`, last name `Shopper` (`MaxioGateway.EnsureCustomer`).
3. Plan = product, brand = product family `eshop-brand-{CatalogBrand.Id}`; "plans a shopper can subscribe to" = non-archived products in those families.
4. Admin plan body: `name`, `monthlyPrice` (at most 2 decimals), `brand` (catalog brand name); interval fixed at 1 month.
5. Restart and switch use `PreserveBalance = true` so a restart does not erase what the shopper owed; switch uses `PreservePeriod = true` (`MaxioGateway.Restart`, `Switch`).
6. Cancel is immediate. Switching a cancelled subscription = `UpdateSubscription(ProductHandle)` + `ReactivateSubscription`, verified on the sandbox.
7. Usage day = the site's calendar day by each usage record's `created_at`; only metered components count.
8. `paid = BalanceInCents <= 0`; a missing balance answers 502, never `true`.
9. Next billing date: noon in the site zone, future dates only, Active/Trialing/PastDue, verified by re-read.
10. Statuses: validation 400; unknown / not-owned 404; Maxio refusals and state conflicts 409/422 with Maxio's reason; Maxio unreachable 503, timeout 504, bad credentials or malformed reply 502.
11. Currency price: create sends the rounded whole number, then an update sets the exact value. NOT verified end to end: the sandbox site has no non-primary currency configured, so the endpoint answers 400 "not a currency this site is set up to price in".
12. Tests: `tests/PublicApiIntegrationTests/SubscriptionEndpoints/MaxioSandboxTests.cs` run against the real sandbox through the in-process API.
