# Maxio Advanced Billing: subscription billing on `src/PublicApi`

SDK: `<plugin-root>/sdk/dotnet/` (root namespace `MaxioAdvancedBilling`). Source paths below are relative to that SDK root; `M/` = `src/MaxioAdvancedBilling/`.

## 1. Scope & sequence

| # | Step | Operations |
| --- | --- | --- |
| 1 | `global.json` roll-forward (`latestMajor`); `ProjectReference` from `src/PublicApi/PublicApi.csproj` to `<plugin-root>/sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`; build before writing code | none |
| 2 | `Maxio` options (bind, validate at start), SDK DI registration, load user-secrets for PublicApi from the env vars | none |
| 3 | Claim/link record in the app's EF store (entity + config + migration) | none |
| 4 | One billing service fronting the SDK: call budget, error translation, reconciliation | all below |
| 5 | `GET /api/subscription-plans` | `ListProductsForProductFamily` |
| 6 | `POST /api/subscriptions` (ensure customer, then subscribe) | `ListProductsForProductFamily`, `ReadCustomerByReference`, `CreateCustomer`, `ListCustomerSubscriptions`, `CreateSubscription`, `FindSubscription` |
| 7 | `GET /api/my-subscriptions` | `ReadCustomerByReference`, `ListCustomerSubscriptions` |
| 8 | Tests (stubbed HTTP), live sandbox verification, user guide | none |

The metered component `api-call` is out of scope (no requested flow records usage).

### Repo facts that bite (read from code)

| Fact | Exemplar |
| --- | --- |
| Endpoint pattern: `IEndpoint<IResult, TRequest, TDep>` + `AddRoute`; scoped dependencies arrive as lambda parameters; `.Produces<>().WithTags()` | `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` |
| `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]` must be explicit, because `AddIdentity` is also registered | same, and `src/PublicApi/Program.cs` |
| The JWT carries only `ClaimTypes.Name` (the user name, an email) and roles; no user id, no first/last name | `src/Infrastructure/Identity/IdentityTokenClaimService.cs` |
| `ExceptionMiddleware` maps `DuplicateException` to 409 and everything else to 500 with `exception.Message`; an SDK message carries the provider URL, so translate before it gets there | `src/PublicApi/Middleware/ExceptionMiddleware.cs` |
| Records live in `CatalogContext` via `IRepository<T>` (`T : IAggregateRoot`); configs are auto-applied from the assembly; `UseOnlyInMemoryDatabase` switches the provider | `src/Infrastructure/Data/CatalogContext.cs`, `src/Infrastructure/Dependencies.cs` |
| The SDK's `netstandard2.0` build needs `System.Text.Json` 10.x and `Microsoft.Extensions.*` 10.x; a project that references the SDK and also references a lower version of one of these directly will fail restore (downgrade). Reference it from PublicApi only | `Directory.Packages.props` |
| `tests/PublicApiIntegrationTests` boots the real `Program`; a startup check for Maxio settings breaks it unless its `appsettings.test.json` carries obviously fake `Maxio:*` placeholders (never real values) | `src/PublicApi/Program.cs` line 31 |
| `baseUrls` / launch profile already use port 21243 (https) | `src/PublicApi/appsettings.json` |

## 2. CONTRACT SHEET

**WARNING: signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter, built with an object initializer using the record's own property names, never flat arguments.**
**WARNING: every SDK type is written with the namespace its source path implies, taken from the path given for THAT type, never from where a neighbouring type sits.**

Namespaces: `MaxioAdvancedBilling` (client, options, `AddMaxioAdvancedBillingClient`), `.Servers`, `.Models`, `.Models.Enums`, `.Models.AnyOf`, `.Errors`, `.Requests.Customers`, `.Requests.Subscriptions`, `.Requests.ProductFamilies`, `.Core` (`RequestOptions`), `.Core.Configuration` (`RetryOptions`), `.Core.Exceptions`, `.Core.ErrorResponse` (`RawError`), `.Core.Authentication.Basic`.

Every method also takes `(RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` after the request record.

| Operation | Request record | Body fields used | Response, fields read | Error case | Paging | Source |
| --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies.ListProductsForProductFamily` returns `IReadOnlyList<ProductResponse>` | `ListProductsForProductFamilyRequest { ProductFamilyId: string (required; the id, or `handle:` + handle), Page: int = 1, PerPage: int = 20 (max 200), IncludeArchived: bool? }` | none | `ProductResponse.Product` (required) : `Product { Id int?, Handle string?, Name string?, Description string?, PriceInCents (price_in_cents) long?, Interval int?, IntervalUnit (interval_unit) IntervalUnit?, ArchivedAt DateTimeOffset?, RequireCreditCard bool? }` | A: `ApiException<ListProductsForProductFamilyError>`; `TryGetString` [404], `TryGetRawError` | manual `Page`/`PerPage` | `map/operations/ProductFamilies.md`, `M/Models/Product.cs` |
| `client.Customers.ReadCustomerByReference` returns `CustomerResponse` | `ReadCustomerByReferenceRequest { Reference: string (required) }` | none | `CustomerResponse.Customer` (required) : `Customer { Id int?, Reference string?, Email string? }` | B: `ApiException<RawError>` | none | `map/operations/Customers.md`, `M/Models/Customer.cs`. "Missing reference answers 404": confirmed live; treat only `StatusCode == NotFound` as absent; every other failure is a failure |
| `client.Customers.CreateCustomer` returns `CustomerResponse` | `CreateCustomerOperationRequest { Body: CreateCustomerRequest? (send it) }` | `CreateCustomerRequest { Customer (customer): CreateCustomer, required }`; `CreateCustomer { FirstName (first_name) string required, LastName (last_name) string required, Email (email) string required, Reference (reference) string? (send it) }` | `Customer.Id` (nullable: a null is a failure) | A: `ApiException<CreateCustomerError>`; `TryGetCustomerErrorResponseModel` [422] : `CustomerErrorResponseModel { Errors (errors): ErrorsCustomerErrorResponse? (union in .Models.AnyOf) }`, `TryGetRawError` | none | `map/operations/Customers.md`, `M/Models/CreateCustomer.cs`; method remarks: `reference` is unique per customer |
| `client.Customers.ListCustomerSubscriptions` returns `IReadOnlyList<SubscriptionResponse>` | `ListCustomerSubscriptionsRequest { CustomerId: int (required) }` | none | `SubscriptionResponse.Subscription` (nullable): see the next row | B: `ApiException<RawError>` | none (record has no paging members) | `map/operations/Customers.md` |
| `client.Subscriptions.CreateSubscription` returns `SubscriptionResponse` | `CreateSubscriptionOperationRequest { Body: CreateSubscriptionRequest? (send it) }` | `CreateSubscriptionRequest { Subscription (subscription): CreateSubscription, required }`; `CreateSubscription { ProductHandle (product_handle) string?, CustomerId (customer_id) int?, Reference (reference) string?, PaymentCollectionMethod (payment_collection_method) CollectionMethod? }`. Nothing is marked required; send all four. Deliberately omitted: `product_id`, price point fields, `customer_reference`, `customer_attributes`, all payment profile/card/bank fields, `next_billing_at`, coupons, components | `Subscription? { Id int?, State SubscriptionState?, ProductPriceInCents (product_price_in_cents) long?, NextAssessmentAt (next_assessment_at) DateTimeOffset?, CurrentPeriodEndsAt (current_period_ends_at) DateTimeOffset?, CreatedAt, Currency string?, Reference string?, PaymentCollectionMethod, Product: Product?, Customer: Customer? }`. All optional: null-check | A: `ApiException<CreateSubscriptionError>`; `TryGetErrorListResponseModel` [422] : `ErrorListResponseModel { Errors (errors): IReadOnlyList<string> required }`, `TryGetRawError` | none | `map/operations/Subscriptions.md`, `M/Models/CreateSubscription.cs`, `M/Models/Subscription.cs`. Acceptance with no payment profile + `remittance` on this site: confirmed live (§6) |
| `client.Subscriptions.FindSubscription` returns `SubscriptionResponse` | `FindSubscriptionRequest { Reference: string? (send it) }` | none | as above | A: `ApiException<FindSubscriptionError>`; `TryGetNoContent` [404], `TryGetRawError` | none | `map/operations/Subscriptions.md` |

Next billing date to report: `NextAssessmentAt`, falling back to `CurrentPeriodEndsAt` (per their member docs the first tracks retries after a failed renewal). Price: `ProductPriceInCents` (what this subscription is on), not the catalog's current price.

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The caller's `planHandle` must equal the `Product.Handle` of a non-archived product returned for the configured product family | `CreateSubscription` ← `ListProductsForProductFamily` | Billing service subscribe method: reads the family's plan list and rejects with 400 before any customer or subscription write |

The customer id/reference and subscription reference are never caller-supplied; they come from the token identity and the server's own record.

### Enum values (`OpenStringEnum<T>`, not C# enums)

| Type | Members (wire) | Source |
| --- | --- | --- |
| `CollectionMethod` | `Automatic` (automatic), `Remittance` (remittance), `Prepaid` (prepaid), `Invoice` (invoice) | `M/Models/Enums/CollectionMethod.cs` |
| `SubscriptionState` | `Pending`, `FailedToCreate` (failed_to_create), `Trialing`, `Assessing`, `Active`, `SoftFailure` (soft_failure), `PastDue` (past_due), `Suspended`, `Canceled`, `Expired`, `Paused`, `Unpaid`, `TrialEnded` (trial_ended), `OnHold` (on_hold), `AwaitingSignup` (awaiting_signup) | `M/Models/Enums/SubscriptionState.cs` |
| `IntervalUnit` | `Day` (day), `Month` (month) | `M/Models/Enums/IntervalUnit.cs` |

### Client, auth, server

| Fact | Detail | Source |
| --- | --- | --- |
| Registration | `services.AddMaxioAdvancedBillingClient(Action<MaxioAdvancedBillingClientOptions>)` returns `IHttpClientBuilder`; singleton client; named client `ServiceCollectionExtensions.HttpClientName`; `LoggerFactory` filled from DI | `M/ServiceCollectionExtensions.cs` |
| Auth | `options.BasicAuth = new BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }` | `sdk-map.md` Servers & auth |
| Environment | `options.Environment = ServerEnvironment.Us` (default) or `.Eu`; no sandbox member | `M/Servers/ServerEnvironment.cs` |
| Subdomain | `options.Server.Production.Us.Site` / `.Eu.Site` (default is the literal `subdomain`, so it must be set) | `M/Servers/ProductionOptions.cs` |
| Base URL override | when `Maxio:BaseUrl` is non-blank: `options.Server.Production.<selected env>.BaseUrl = value`; used as given (a trailing slash is trimmed; a literal `{site}` would be substituted) | `M/Core/Models/UrlTemplate.cs` |
| Call options | `options.Timeout` (per attempt), `options.Retry = new RetryOptions { MaxRetries = … }`, per call `new RequestOptions { MaxRetries = 0 }` | `sdk-map.md` |

## 3. Trap notes

| Step | Hazard | Load |
| --- | --- | --- |
| 2 | The DI configure callback runs at first resolution, not at startup, so a bad setting surfaces late; client/handler lifetime choices are baked in | MUST load `maxio-advanced-billing:dotnet-client-initialization` |
| 2 | A blank credential part or an env-var fallback can mask a missing secret until the first call | MUST load `maxio-advanced-billing:dotnet-authentication` |
| 2 | What `Timeout` actually bounds, and which statuses resend a POST under default retry settings | MUST load `maxio-advanced-billing:dotnet-configuration-resilience` |
| 4 | How request records, cancellation tokens and `requestOptions` are passed; positional mistakes compile in surprising ways | MUST load `maxio-advanced-billing:dotnet-calling-endpoints` |
| 4 | `CollectionMethod`/`SubscriptionState`/`IntervalUnit` comparison and serialization into your DTOs; unknown values; nullable members on every response | MUST load `maxio-advanced-billing:dotnet-models` |
| 4 | Which exceptions reach the catch for each write, and which of them leave the outcome unknown, including your own cancellation | MUST load `maxio-advanced-billing:dotnet-error-handling` |
| 5 | A manual page loop with no independent bound, or one that truncates silently | MUST load `maxio-advanced-billing:dotnet-configuration-resilience` |
| 8 | Which seam to stub, and how retries distort "was it sent once" assertions | MUST load `maxio-advanced-billing:dotnet-testing` |

## 4. REQUIRED READING (load all before implementing)

| Skill | Governs |
| --- | --- |
| `maxio-advanced-billing:dotnet-client-initialization` | step 2 |
| `maxio-advanced-billing:dotnet-authentication` | step 2 |
| `maxio-advanced-billing:dotnet-configuration-resilience` | steps 2, 4, 5 |
| `maxio-advanced-billing:dotnet-calling-endpoints` | steps 4-7 |
| `maxio-advanced-billing:dotnet-models` | steps 4-7 |
| `maxio-advanced-billing:dotnet-error-handling` | step 4 |
| `maxio-advanced-billing:dotnet-testing` | step 8 |

Hazard row: a body that does not match its declared type (a drifted or malformed **2xx** response, such as a missing `required` member, or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape) surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Bind section `Maxio` (`ApiKey`, `Subdomain`, `ProductFamilyHandle`, `BaseUrl`) from `IConfiguration`; `ValidateOnStart` rejects blank `ApiKey`, blank `ProductFamilyHandle`, blank `Subdomain` when `BaseUrl` is blank, and a non-blank `BaseUrl` that is not an absolute http(s) URI. Password is the constant `x`. No values in any file |
| 2 | Secret sourcing & rotation | Dev: user-secrets of PublicApi (`UserSecretsId` already present; loaded in Development only), filled from `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, `MAXIO_DEFAULT_PRODUCT_FAMILY`. Elsewhere: `Maxio__*` configuration. Client is a singleton, so rotation needs a restart |
| 3 | Total timeout budget | Per attempt 10 s; one 30 s linked `CancellationToken` per inbound request covering all SDK calls, applied in the billing service. A reconciliation re-read gets its own fresh 10 s token. Once a write is started, do not tie it to `RequestAborted` |
| 4 | Retries | Client `MaxRetries = 2` (GETs). `CreateCustomer` and `CreateSubscription` pass `new RequestOptions { MaxRetries = 0 }` |
| 5 | Idempotency & ambiguous writes | `CreateCustomer`: no key member on the request record; `reference` is unique at the provider, so it is the natural key; reconcile with `ReadCustomerByReference`. `CreateSubscription`: no key member; reference uniqueness is not stated, so it is not relied on; reconcile with `FindSubscription` on a per-attempt reference stored before the call. The injected `Idempotency-Key` header is not a key |
| 6 | Observability | Information: operation, outcome, app correlation id, customer id, subscription id, plan handle. Warning: provider 4xx with status and `errors` strings, claim conflicts. Error: 5xx/transport/deserialization/unknown outcome with status and subscription reference. The error models declare no provider correlation id |
| 7 | Sensitive data | Customer name and email are in the `CreateCustomer` body; no card/bank data. `LogRequestBody` stays false; `LoggerFactory` comes from DI (so the `MAXIO_ADVANCED_BILLING_LOG` fallback is inactive). Do not log request bodies or echo provider messages unfiltered to callers |
| 8 | Environment selection | Only the `Production` server group is used (not `Ebb`). Default `Us` host with `Maxio:Subdomain`; `Maxio:BaseUrl`, when set, wins. Optional `Maxio:Environment` (`US` default or `EU`). Sandbox is a separate site, selected only by subdomain/key: test runs stub HTTP, live verification uses the sandbox credentials |
| 9 | Duplicate prevention | See DUPLICATE CLAIMS |
| 10 | Partial results | Plan list response carries `isTruncated` |
| 11 | Unknown outcomes | See UNKNOWN OUTCOMES |
| 12 | Missing local records | Plans and my-subscriptions read the provider, never the local record. `my-subscriptions`: `ReadCustomerByReference` with the reference derived from the token; 404 gives an empty list. Subscribe with no local claim (fresh in-memory DB): look the customer up by reference, then `ListCustomerSubscriptions`, and return an existing live subscription for that plan instead of creating one |

### DUPLICATE CLAIMS

Claim store: a new table in `CatalogContext` whose **primary key** is the claim key (string), holding status (`Pending`/`Completed`/`Unknown`), the provider reference, the provider id, and the created time. Decided: entity `BillingClaim` (`ApplicationCore/Entities/SubscriptionAggregate`), store `Infrastructure/Data/BillingClaimStore`, migration `AddBillingClaims` (that table only). A per-claim `Token` is the concurrency token, so a stale holder cannot release a newer claim. The two user-derived parts of a key are SHA-256 hashed so the email never reaches database error logs.

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | claim row, key `customer:{sha256(customerReference)}` in `CatalogContext` | primary key on the insert | `catch` in `BillingClaimStore.TryClaimAsync` (`DbUpdateException`, and `ArgumentException` which the in-memory provider throws: confirmed live; rethrows unless the row exists) | claim: `SubscriptionBillingService.ClaimOrFindAsync` (from `EnsureCustomerAsync`); then SDK call: `CreateCustomerAsync` |
| `CreateSubscription` | claim row, key `subscription:{sha256(customerReference)}:{planHandle}` in `CatalogContext`, storing the per-attempt subscription reference | primary key on the insert | same `catch`, `BillingClaimStore.TryClaimAsync` | claim: `SubscriptionBillingService.ClaimOrFindAsync` (from `CreateSubscriptionOnceAsync`); then SDK call: `_client.Subscriptions.CreateSubscription` in `CreateSubscriptionOnceAsync` |

Claim rules (claim, then SDK call, then record the result):
- Release the claim when the provider refuses (4xx, including 422). For `CreateCustomer` 422, first re-read by reference: if the customer exists, use it and complete the claim.
- On conflict: re-read the provider. Found: return it (idempotent success). Not found and `Pending` younger than 2 minutes: poll for up to 8 s, then 409 "in progress". Not found and `Unknown` younger than 1 minute: 503 "not confirmed". Not found and older than that, or `Completed` for something the provider no longer holds: release exactly that claim (match its token) and claim again. A duplicate that finds the subscription still `pending` waits up to 8 s for it to activate (`ExistingAsync`).
- "Live" means any state other than `Canceled`, `Expired`, `FailedToCreate`, `TrialEnded`.
- A failed insert leaves the entity tracked on that `DbContext`; do not save again on it without clearing it.

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` (`PerPage = 200`, stop on a short page) | 5 pages | `isTruncated: bool` on the plan-list result and the `GET /api/subscription-plans` response; subscribe answers 503, not 400, if the handle is not found in a truncated list | `SubscriptionBillingService.FetchPlansAsync` sets `PlanList.IsTruncated`; `SubscriptionPlanListEndpoint` copies it to the response; `EnsurePlanIsOfferedAsync` answers 503 |

### UNKNOWN OUTCOMES

Applies to: `SdkConnectionException`/`SdkTimeoutException`, a cancellation of your own budget token during the write, `ResponseDeserializationException` on 2xx, and provider 5xx.

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference` | customer reference derived from the token identity | `catch ... when (LeavesOutcomeUnknown)` in `CreateCustomerAsync` calling `SettleCustomerAsync` | `ADroppedConnectionAfterCreatingTheCustomerIsSettledByReadingItBack`, `AnUnconfirmedCustomerIsNotResentUntilTheClaimExpires` |
| `CreateSubscription` | `FindSubscription` | per-attempt subscription reference stored on the claim | `catch ... when (LeavesOutcomeUnknown)` in `CreateSubscriptionOnceAsync` calling `SettleSubscriptionAsync` | `ADroppedConnectionAfterCreatingTheSubscriptionIsSettledByReadingItBack`, `AnUnconfirmedSubscriptionIsNotResentUntilTheClaimExpires` |

In each row: settle in the write's own `catch`. Found: record it and return success. Not found or the re-read fails: mark the claim `Unknown` and answer 503; the claim-conflict path above settles it on a later request.

## 6. Assumptions & Blockers

**Blockers:** none.

**Assumptions**
1. `CreateSubscription` sends `PaymentCollectionMethod = CollectionMethod.Remittance`, because no card is captured anywhere in scope. Confirmed live: the sandbox answered 201 and the subscription became `active`.
2. Customer reference = `eshop-` + lower-cased token user name, not the Identity GUID (the in-memory store regenerates GUIDs on each restart, which would duplicate Maxio customers). Decided as stated: `SubscriptionBillingService.CustomerReferenceFor`.
3. eShop has no first/last name: `FirstName` = local part of the email, `LastName` = `eShop Customer`, `Email` = the token user name. Decided as stated: `CreateCustomerAsync`.
4. `POST /api/subscriptions` body is `{ "planHandle": "..." }`, required. No default handle is hard-coded (the build must run against another catalog). Decided as stated: `CreateSubscriptionEndpoint`.
5. One live subscription per user per plan; a user may hold both plans. A repeat request returns the existing one (200; a new one is 201). Decided as stated: `SubscribeAsync` / `CreateSubscriptionEndpoint`.
6. Caller-facing errors: unknown plan 400, provider 422 passed as 422 with its messages, claim in progress 409, provider 401/403/429 and configuration faults (family 404) 502/503, transport 502, unknown outcome 503. Decided: `TranslateAsync` and `Refused` raise `BillingException`, rendered by `ExceptionMiddleware`; provider 401/403 and family 404 are 502, 429 is 503, budget exhaustion on a read is 504.
7. In-memory mode loses claims on restart and protects a single instance only; SQL Server mode is durable. Duplicates across restarts are still caught by the provider lookups (row 12).
8. `Maxio:Environment` (`US` default, or `EU`; anything else stops startup) is an extra optional key beyond the four the task names; the task gives no mapping for `MAXIO_ENVIRONMENT`.
9. The SDK is a machine-local `ProjectReference` into the plugin directory (override with `MaxioSdkRoot`): CI, Docker (`src/PublicApi/Dockerfile`) and other machines need the plugin. State this at handover.
