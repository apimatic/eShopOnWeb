# Maxio Advanced Billing: subscription billing for eShopOnWeb (PublicApi)

SDK root (plugin-relative): `sdk/dotnet/`. All source paths below are relative to it, under `src/MaxioAdvancedBilling/` unless they start with `map/` or `sdk-map.md`. No credential values appear in this file, only variable and key names.

## 1. Scope & sequence

| # | Step | SDK operations |
| --- | --- | --- |
| 1 | Build prerequisites: `global.json` `rollForward` to `latestMajor` (SDK needs C# 14 / .NET 10 SDK). `dotnet add src/Infrastructure reference <plugin-root>/sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`. The app (net8.0) consumes the SDK's `netstandard2.0` build, which pulls `System.Text.Json` and `Microsoft.Extensions.*` 10.x; `ApplicationCore` directly pins `System.Text.Json` 8.0.3, so bump in `Directory.Packages.props` only if restore reports a downgrade | none |
| 2 | Credentials: `dotnet user-secrets set --project src/PublicApi` for `Maxio:ApiKey` (from `MAXIO_API_KEY`), `Maxio:Subdomain` (from `MAXIO_SITE_SUBDOMAIN`), `Maxio:ProductFamilyHandle` (from `MAXIO_DEFAULT_PRODUCT_FAMILY`), `Maxio:Environment` (from `MAXIO_ENVIRONMENT`). `Maxio:BaseUrl` unset. PublicApi already has a `UserSecretsId`; secrets load only in `Development` | none |
| 3 | `ApplicationCore`: `ISubscriptionBillingService` with app-owned DTOs (plan catalog, subscription view), a billing exception carrying a failure kind, a claim entity (section 5) | none |
| 4 | `Infrastructure`: settings class + validation, `AddMaxioBilling(configuration)` registration, `MaxioSubscriptionBillingService`, claim entity config in `CatalogContext` + EF migration (SQL Server path calls `Migrate`; `dotnet-ef` is in `src/Web/.config/dotnet-tools.json`). Call `AddMaxioBilling` from `PublicApi/Program.cs` only, never from `Dependencies.ConfigureServices` (the Web host shares it) | all below |
| 5 | Plan catalog read | `ProductFamilies.ListProductsForProductFamily` |
| 6 | Subscribe: validate plan, claim, ensure customer, check existing, create, record | `Customers.ReadCustomerByReference`, `Customers.CreateCustomer`, `Customers.ListCustomerSubscriptions`, `Subscriptions.CreateSubscription`, `Subscriptions.FindSubscription` |
| 7 | My subscriptions (no customer yet = empty list; never creates one) | `Customers.ReadCustomerByReference`, `Customers.ListCustomerSubscriptions` |
| 8 | `PublicApi/SubscriptionEndpoints/`: `GET api/subscription-plans`, `POST api/subscriptions` (body `{ "planHandle": "..." }`; 201 new, 200 already subscribed, 202 outcome unconfirmed), `GET api/my-subscriptions`. All three `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]` (Identity registration makes cookie the default challenge). Map the billing exception in `Middleware/ExceptionMiddleware.cs` (today it echoes `exception.Message` on 500) | none |
| 9 | Tests (stubbed `HttpClient`): duplicate/concurrent subscribe, unknown outcome, plan validation. The existing `PublicApiIntegrationTests` and `FunctionalTests` boot this host, so they need obviously fake `Maxio:*` values in test configuration once startup validation exists. Then live sandbox verification with `UseOnlyInMemoryDatabase=true` | all |

Exemplars: endpoint `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` (plus its `.Request`/`.Response` sibling files, `BaseRequest`/`BaseResponse`); EF config `src/Infrastructure/Data/Config/BasketConfiguration.cs`; DI `src/PublicApi/Program.cs`.

## 2. CONTRACT SHEET

**WARNING: signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.**

**WARNING: write every SDK type with the namespace its source path implies, taken from the path given for THAT type, never from where a neighbouring type sits.** (`Models/` = `MaxioAdvancedBilling.Models`; `Models/Enums/` = `...Models.Enums`; `Models/AnyOf/` = `...Models.AnyOf`; `Errors/` = `...Errors`; `Requests/<C>/` = `...Requests.<C>`; `Servers/` = `...Servers`; `Core/Exceptions/` = `...Core.Exceptions`; `Core/ErrorResponse/` = `...Core.ErrorResponse`; `Core/Authentication/Basic/` = `...Core.Authentication.Basic`; `Core/Configuration/` = `...Core.Configuration`; `Core/` `RequestOptions` = `...Core`.) The SDK has its own `Models.CreateSubscriptionRequest`; do not import `MaxioAdvancedBilling.Models` where an app type of that name is in scope.

All operations: trailing `RequestOptions? requestOptions = null, CancellationToken cancellationToken = default`.

| Operation and signature | Request record members | Body model fields `Name (wire): type` | Response, fields read | Error | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies.ListProductsForProductFamily(ListProductsForProductFamilyRequest request, ...)` | `ProductFamilyId: string, required` (family id **or** `handle:<handle>`); `Page: int = 1`; `PerPage: int = 20` (max 200); `IncludeArchived: bool?` (leave unset) | none | `Task<IReadOnlyList<ProductResponse>>`; `ProductResponse.Product` (`product`, required) then `Handle (handle): string?`, `Name (name): string?`, `Description (description): string?`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): IntervalUnit?`, `ArchivedAt (archived_at): DateTimeOffset?` | **A** `ApiException<ListProductsForProductFamilyError>`: `TryGetString(out string?)` [404], `TryGetRawError` | `page`/`per_page`, no SDK helper | `map/operations/ProductFamilies.md`, `Models/Product.cs`, `Errors/ListProductsForProductFamilyError.cs` |
| `client.Customers.ReadCustomerByReference(ReadCustomerByReferenceRequest request, ...)` | `Reference: string, required` | none | `Task<CustomerResponse>`; `.Customer` (`customer`, required) then `Id (id): int?`, `Reference (reference): string?` | **B** `ApiException<RawError>`; absent = 404 (confirmed against the sandbox; only 404 is treated as absent, any other status as failure) | none | `map/operations/Customers.md`, `Models/Customer.cs` |
| `client.Customers.CreateCustomer(CreateCustomerOperationRequest request, ...)` | `Body: CreateCustomerRequest?` | `CreateCustomerRequest.Customer (customer): CreateCustomer, required`; `CreateCustomer`: `FirstName (first_name): string, required`, `LastName (last_name): string, required`, `Email (email): string, required`, `Reference (reference): string?` (send it) | `Task<CustomerResponse>` as above | **A** `ApiException<CreateCustomerError>`: `TryGetCustomerErrorResponseModel` [422] then `Errors (errors): ErrorsCustomerErrorResponse?` (AnyOf: `TryGetCustomerError` then `CustomerError.Customer: string?`; `TryGetListOfString`; `TryGetUnknown`); `TryGetRawError`. Docs: one customer per reference. That a duplicate returns 422 is `UNVERIFIED`: on 422 re-read by reference before reporting | none | `map/operations/Customers.md`, `Models/CreateCustomer.cs`, `Errors/CreateCustomerError.cs`, `Models/AnyOf/ErrorsCustomerErrorResponse.cs` |
| `client.Customers.ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, ...)` | `CustomerId: int, required` | none | `Task<IReadOnlyList<SubscriptionResponse>>`; `.Subscription` (`subscription`, **nullable**: skip nulls), fields below | **B** `ApiException<RawError>` | none (no paging members) | `map/operations/Customers.md` |
| `client.Subscriptions.CreateSubscription(CreateSubscriptionOperationRequest request, ...)` | `Body: CreateSubscriptionRequest?` | `CreateSubscriptionRequest.Subscription (subscription): CreateSubscription, required`; `CreateSubscription` (all optional in type): send `ProductHandle (product_handle): string?`, `CustomerId (customer_id): int?`, `Reference (reference): string?`. Also send `PaymentCollectionMethod (payment_collection_method): CollectionMethod?` = `Remittance` (see A5). Deliberately not sent: `ProductId`, price point members, `CustomerReference`, `CustomerAttributes`, `PaymentProfileId`, payment/card/bank attributes | `Task<SubscriptionResponse>`; `.Subscription` nullable (null on success = unknown outcome) | **A** `ApiException<CreateSubscriptionError>`: `TryGetErrorListResponseModel` [422] then `Errors (errors): IReadOnlyList<string>, required`; `TryGetRawError` | none | `map/operations/Subscriptions.md`, `Models/CreateSubscription.cs`, `Errors/CreateSubscriptionError.cs`, `Models/ErrorListResponseModel.cs` |
| `client.Subscriptions.FindSubscription(FindSubscriptionRequest request, ...)` | `Reference: string?` | none | `Task<SubscriptionResponse>` | **A** `ApiException<FindSubscriptionError>`: `TryGetNoContent(out RawError?)` [404], `TryGetRawError` | none | `map/operations/Subscriptions.md`, `Errors/FindSubscriptionError.cs` |

**`Subscription` fields read** (`Models/Subscription.cs`, all nullable): `Id (id): int?`, `State (state): SubscriptionState?`, `Reference (reference): string?`, `ProductPriceInCents (product_price_in_cents): long?` (recurring amount subscribed, show this as price), `Currency (currency): string?`, `NextAssessmentAt (next_assessment_at): DateTimeOffset?`, `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?`, `CreatedAt (created_at): DateTimeOffset?`, `Product (product): Product?` (`Handle`, `Name`, `Interval`, `IntervalUnit`), `Customer (customer): Customer?`. "Next billing date" = `NextAssessmentAt ?? CurrentPeriodEndsAt`, and none for an ended subscription (`MaxioSubscriptionBillingService.ToView`).

**Enums** (open string enums, not C# enums; `.Value` is the public wire string):

| Type | Members (wire) | Source |
| --- | --- | --- |
| `SubscriptionState` | Docs "live": `Active` active, `Assessing` assessing, `Pending` pending, `Trialing` trialing, `Paused` paused. "Problem": `PastDue` past_due, `SoftFailure` soft_failure, `Unpaid` unpaid. "End of life": `Canceled` canceled, `Expired` expired, `FailedToCreate` failed_to_create, `OnHold` on_hold, `Suspended` suspended, `TrialEnded` trial_ended. Also `AwaitingSignup` awaiting_signup | `Models/Enums/SubscriptionState.cs` |
| `IntervalUnit` | `Day` day, `Month` month | `Models/Enums/IntervalUnit.cs` |
| `CollectionMethod` | `Automatic`, `Remittance`, `Prepaid`, `Invoice`. Docs: Relationship Invoicing takes remittance/automatic/prepaid; legacy Statements takes invoice/automatic | `Models/Enums/CollectionMethod.cs`, `Models/CreateSubscription.cs` |

States that block a new subscription to the same plan: every state except `Canceled`, `Expired`, `FailedToCreate`, `TrialEnded`, including unknown values (`MaxioSubscriptionBillingService.HasEnded` / `FindLive`).

**Client, auth, server facts**

| Fact | Value | Source |
| --- | --- | --- |
| Registration | `services.AddMaxioAdvancedBillingClient(Action<MaxioAdvancedBillingClientOptions>)` returns `IHttpClientBuilder`; client is a singleton; callback runs once at first resolve; `LoggerFactory` filled from DI | `ServiceCollectionExtensions.cs` |
| Auth | `options.BasicAuth = new BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }` (both `required`) | `sdk-map.md` Servers & auth |
| Environment | `options.Environment = ServerEnvironment.Us` (default) or `.Eu` | `Servers/ServerEnvironment.cs` |
| Site | `options.Server.Production.Us.Site` / `.Eu.Site` = `Maxio:Subdomain` (default literal `"subdomain"`) | `Servers/ProductionOptions.cs` |
| Base URL override | `options.Server.Production.Us.BaseUrl` / `.Eu.BaseUrl` = `Maxio:BaseUrl`, set on the selected environment. The SDK only substitutes `{site}` and trims a trailing `/` | `Core/Models/UrlTemplate.cs` |
| Options | `Timeout` (`TimeSpan`, default 100 s), `Retry` (`RetryOptions`, `MaxRetries` 3), per call `new RequestOptions { MaxRetries, Timeout }` | `sdk-map.md`, `Core/RequestOptions.cs` |
| Exceptions | `SdkException` (`Method`, `RequestUri`); `ApiException` (`StatusCode`, `Headers`) with `ApiException<TError>` (`Error`) and `ResponseDeserializationException`; `SdkConnectionException` with `SdkTimeoutException`; `AuthSchemeException` | `Core/Exceptions/` |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Caller's `planHandle` must be a non-archived product of the configured family; send the handle as the list returned it | `CreateSubscription` <- `ListProductsForProductFamily` | `MaxioSubscriptionBillingService.SubscribeAsync`, against the same catalog method the plans endpoint uses, before any claim or write |
| `customer_id` is only ever the id Maxio returned for the token user's reference; never taken from the request | `CreateSubscription` <- `ReadCustomerByReference` / `CreateCustomer` | `MaxioSubscriptionBillingService.SubscribeAsync` (ensure-customer step) |
| Listing uses only the customer id resolved from the token user's reference | `ListCustomerSubscriptions` <- `ReadCustomerByReference` / `CreateCustomer` | `MaxioSubscriptionBillingService.GetMySubscriptionsAsync` |
| Reference searched after a failed create is the one that was sent and stored on the claim | `FindSubscription` <- `CreateSubscription` | `MaxioSubscriptionBillingService.SubscribeAsync` |

## 3. Trap notes

| Step | Hazard | MUST load |
| --- | --- | --- |
| 4 registration | What the registered client's lifetime does to DNS changes and secret rotation; where transport settings belong | **MUST load `maxio-advanced-billing:dotnet-client-initialization`** |
| 4 auth | A blank (not missing) credential and the `password` part both affect whether a startup check really protects the first call | **MUST load `maxio-advanced-billing:dotnet-authentication`** |
| 4 server | Setting `BaseUrl` or `Site` on the wrong environment node, or after construction, has non-obvious effects | **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 4, 6 budgets | What `Timeout` actually bounds, and which calls and statuses get resent, including writes | **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 5 paging | A hand-driven page loop needs a stop rule and a way to report truncation | **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 5-7 calls | Request record vs body wrapper vs response envelope nesting | **MUST load `maxio-advanced-billing:dotnet-calling-endpoints`** |
| 5-7 mapping | Open enums, nullable response members, AnyOf error payload | **MUST load `maxio-advanced-billing:dotnet-models`** |
| 6-8 errors | Which exceptions a typed catch misses; what a failed write does and does not tell you; which provider statuses are the caller's fault | **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| 6 writes | A cancelled or timed-out create may still have happened; reusing the request's abort token for writes changes what you can recover | **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 9 tests | Where the stub seam is, how retries distort send counts, how to fail a connection | **MUST load `maxio-advanced-billing:dotnet-testing`** |

## 4. REQUIRED READING (load all before implementation starts)

| Skill | Governs |
| --- | --- |
| `maxio-advanced-billing:dotnet-client-initialization` | DI registration (step 4) |
| `maxio-advanced-billing:dotnet-authentication` | credentials and fail-fast (steps 2, 4) |
| `maxio-advanced-billing:dotnet-configuration-resilience` | timeouts, retries, base URL, paging, logging, unknown outcomes (steps 4-6) |
| `maxio-advanced-billing:dotnet-calling-endpoints` | every SDK call (steps 5-7) |
| `maxio-advanced-billing:dotnet-models` | payloads and response mapping (steps 5-7) |
| `maxio-advanced-billing:dotnet-error-handling` | the error boundary (steps 4-8) |
| `maxio-advanced-billing:dotnet-testing` | tests (step 9) |

Hazard row (verbatim): a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

**Claim design** (app-owned, `CatalogContext`): entity `BillingClaim` with string primary key `Key` (`customer:{userId}` or `subscription:{userId}:{planHandle}`; the Identity id keeps email addresses out of the table and out of store errors), `Status` (InProgress, Completed, Unknown), `ProviderReference`, `ProviderId: int?`, `UpdatedAt`, `Version: Guid` marked as concurrency token. Acquire: no row = insert InProgress; row Completed, Unknown, or InProgress older than 2 minutes = flip to InProgress with a new `Version`; fresh InProgress = the second request polls for up to 10 s (so a double click gets the same subscription back), then 409 "already in progress". A claim left Unknown blocks another create for 1 minute (202). Inside the claim, always re-read Maxio before creating, so sequential repeats, restarts (empty in-memory store) and cancelled subscriptions are all settled from Maxio. Definitive provider refusal deletes the row; success sets Completed; unresolved sets Unknown.

`userName` = `ApplicationUser.UserName` loaded through `UserManager.FindByNameAsync(User.Identity.Name)`. The token's name claim is whatever casing was typed at login (`IdentityTokenClaimService`), so it must not be used raw. Customer `reference` = that `userName`. Subscription `reference` = `{userName}:{planHandle}:{n}`, `n` = number of that customer's ended subscriptions for that plan (same value for concurrent or repeated attempts, new after a cancellation).

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | `IConfiguration` section `Maxio:` bound to settings with `ValidateOnStart`: `ApiKey` and `ProductFamilyHandle` non-blank; `Subdomain` non-blank unless `BaseUrl` is set; `BaseUrl`, when set, an absolute http(s) URI; `Environment` blank/`US`/`EU` (case-insensitive). Host does not start otherwise. No SDK env-var fallback is relied on; `Password` is the constant the SDK documents |
| 2 | Secret sourcing and rotation | user-secrets (dev) or any configuration provider such as `Maxio__ApiKey` (deployment), loaded from `MAXIO_API_KEY`. Options are built once at first client resolve; rotation requires a restart (accepted, documented in hand-off) |
| 3 | Total timeout budget | `options.Timeout` = 10 s per attempt. Each API request gets 30 s total via one `CancellationTokenSource` in the service. Reads link it to the request's abort token; the subscribe writes and their re-read do **not** link to the abort token (own 30 s budget, plus 10 s for reconciliation) |
| 4 | Write-retry ownership | Both writes are POSTs; pass `new RequestOptions { MaxRetries = 0 }` on `CreateCustomer` and `CreateSubscription` so the SDK never resends them. GETs keep retries with `MaxRetries` = 2 |
| 5 | Idempotency and ambiguous writes | Neither request record has a key member; the `Idempotency-Key` header is not one. Customer: reference lookup (`ReadCustomerByReference`). Subscription: `FindSubscription` by sent reference, then `ListCustomerSubscriptions` matching plan + blocking state |
| 6 | Observability | `ILogger` in the service: Information on created/reused (user id, Maxio customer and subscription ids, plan); Warning on provider rejection (operation, status, `errors`); Error on transport, deserialization, auth, configuration (family 404) and unknown outcome. Error models declare no correlation id: log the request's trace id, plus an `X-Request-Id` header from `ex.Headers` if present (`UNVERIFIED`) |
| 7 | Sensitive data | No card or bank data. Email and name are sent on `CreateCustomer`: `LogRequestBody` stays off; `LoggerFactory` comes from DI (so `MAXIO_ADVANCED_BILLING_LOG` is inert); do not log email or request bodies in app code. API key never logged or returned |
| 8 | Environment selection | Only server group `Production` is used (`Ebb` untouched). `Us` `https://{site}.chargify.com`, `Eu` `https://{site}.ebilling.maxio.com`, or `Maxio:BaseUrl` verbatim. The SDK has no sandbox environment: test traffic stays off live by using a sandbox site and its key; automated tests stub the `HttpClient` |
| 9 | Duplicate prevention under concurrency | `BillingClaim` rows below |
| 10 | Partial results | Plan catalog carries `IsTruncated`, surfaced as `truncated` on the plans response |
| 11 | Unknown outcomes | Settled in the write's own catch by re-read; else claim = Unknown, response 202, and the next subscribe for that key settles it before any create |

**Failure mapping** (one ladder, caller-safe messages): unknown plan = 404; claim busy = 409; provider 422 = 422 with its `errors` strings; provider 401/403, `AuthSchemeException`, family 404, provider 5xx, unreadable 2xx on a read, connection failure = 502; 429 or timeout = 503; unconfirmed write = 202.

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `BillingClaim` `customer:{userId}` in `CatalogContext` | primary key on insert; `Version` concurrency token on re-acquire | claim-acquire method's `catch` for `DbUpdateException` (includes concurrency) and, for the in-memory provider, `ArgumentException` (confirmed: that is what it throws) | `EfBillingClaimStore.TryAcquireAsync` (via `MaxioSubscriptionBillingService.EnsureCustomerAsync`), then `MaxioSubscriptionBillingService.CreateCustomerAsync` |
| `CreateSubscription` | `BillingClaim` `subscription:{userId}:{planHandle}` in `CatalogContext` | same | same | `EfBillingClaimStore.TryAcquireAsync`, then `MaxioSubscriptionBillingService.EnsureSubscriptionAsync` |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` | `PerPage` = 200, stop on a short page, max 10 pages | `PlanCatalog.IsTruncated` to response field `truncated` | `MaxioSubscriptionBillingService.ReadCatalogAsync` |

### UNKNOWN OUTCOMES

Unknown means: `SdkConnectionException` (incl. timeout), `OperationCanceledException` from the app's own budget token, `ResponseDeserializationException` with 2xx, status 408 or 5xx, or a success with a null payload.

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `Customers.ReadCustomerByReference` | `userName` | `catch (... IsOutcomeUnknown)` in `MaxioSubscriptionBillingService.CreateCustomerAsync` | `SubscriptionEndpointsTest.ContinuesWhenTheReplyToTheCustomerCreateIsLost` |
| `CreateSubscription` | `Subscriptions.FindSubscription`, then `Customers.ListCustomerSubscriptions` | stored `ProviderReference`; fallback plan handle + blocking state | `catch (... IsOutcomeUnknown)` and the reconciliation after it in `MaxioSubscriptionBillingService.EnsureSubscriptionAsync` | `SubscriptionEndpointsTest.FindsTheSubscriptionWhenTheReplyToTheCreateIsLost`, `...ReportsAnUnconfirmedCreateAndDoesNotRepeatItStraightAway` |

## 6. Assumptions & Blockers

**Blockers:** none.

**Assumptions / decisions taken without the user (headless):**

- A1. The eShopOnWeb user is identified in Maxio by the stored `UserName` (stable across restarts; Identity GUIDs are regenerated by the in-memory database).
- A2. Identity holds no person name: `first_name` = the part of the username before `@`, `last_name` = `eShopOnWeb`, `email` = the user's email (else username). A token whose user no longer exists gets 401.
- A3. `planHandle` is required on `POST /api/subscriptions`. The sandbox's "default target" plan is not hard-coded, because the build must work against another catalog.
- A4. One blocking subscription per user per plan; repeating a subscribe returns the existing one with 200. Different plans may be held together (no upgrade/downgrade flow).
- A5. RESOLVED against the sandbox: with no `payment_collection_method` Maxio answers 422 "No payment method was on file for the $299.00 balance". The integration sends `CollectionMethod.Remittance` (`EnsureSubscriptionAsync`), and the subscribe then succeeds. A legacy Statements site would need `invoice` instead.
- A6. With `UseOnlyInMemoryDatabase=true` claims live only for one run and one instance; no duplicates after restart because Maxio is re-read before every create. Cross-instance claim enforcement needs the SQL Server path.
- A7. Out of scope: metered `api-call` usage, cancel/reactivate/plan change, webhooks, Web/Blazor UI.
- A8. `Maxio:Environment` is an optional extra key (default US) alongside the four mandated keys, fed from `MAXIO_ENVIRONMENT`.
- A9. The SDK is a `ProjectReference` into the plugin install path: the repo builds only where the plugin exists at that path (Docker and CI builds will not). State this in the hand-off.
- A10. Maxio documents customer `reference` as unique; whether subscription `reference` is enforced unique is `UNVERIFIED`, so correctness does not depend on it (claim plus re-read).
