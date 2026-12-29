# Maxio Advanced Billing plan: recurring subscriptions in eShopOnWeb PublicApi

SDK root (plugin-relative): `sdk/dotnet/` ; map: `sdk/dotnet/sdk-map.md` + `sdk/dotnet/map/operations/*.md`. Business rules: `business-rules/` (ids cited as `createCustomer.1` etc.).

## Repo survey (read-only; pattern -> ONE exemplar)

| Pattern | Exemplar |
| --- | --- |
| New feature folder under `src/PublicApi/<Name>Endpoints/`, namespace `Microsoft.eShopWeb.PublicApi.<Name>Endpoints`, one file per endpoint plus `<Endpoint>.<Request>.cs` / `<Endpoint>.<Response>.cs` | `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` |
| Minimal-API style (`MinimalApi.Endpoint`): class `: IEndpoint<IResult, TRequest, TDeps...>`, `AddRoute(IEndpointRouteBuilder)` maps `app.MapGet/MapPost("api/...")` with lambda delegating to `HandleAsync`, `.Produces<TResponse>().WithTags("<Name>Endpoints")`, XML summary on class. Auto-discovered by `builder.Services.AddEndpoints()` / `app.MapEndpoints()` in `Program.cs` | `src/PublicApi/CatalogItemEndpoints/CatalogItemGetByIdEndpoint.cs` |
| Auth on a route: `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]` on the lambda (the existing one adds `Roles=`; ours omits the role) | `CreateCatalogItemEndpoint.cs` |
| Ardalis style (`EndpointBaseAsync.WithRequest<>.WithActionResult<>`, `[HttpPost]`, `[SwaggerOperation]`) is used only by login | `src/PublicApi/AuthEndpoints/AuthenticateEndpoint.cs` |
| Request/response DTOs: `BaseRequest`/`BaseResponse` (carry `CorrelationId()`), response ctor `(Guid correlationId)` + parameterless | `CatalogItemEndpoints/CreateCatalogItemEndpoint.CreateCatalogItemResponse.cs`, `src/PublicApi/BaseResponse.cs` |
| Errors: endpoints return `Results.NotFound()` / `Results.Ok` / `Results.Created`; unhandled exceptions go to `ExceptionMiddleware` (maps `DuplicateException` -> 409, everything else -> 500 with `ex.Message`, which would leak provider text; map our own exceptions before it) | `src/PublicApi/Middleware/ExceptionMiddleware.cs` |
| DI/config in `Program.cs` (`builder.Configuration.AddEnvironmentVariables()` runs AFTER most registrations; `UserSecretsId` already in `PublicApi.csproj`, so user-secrets load in Development) | `src/PublicApi/Program.cs`, `src/PublicApi/PublicApi.csproj` |
| Caller identity: the JWT carries only `ClaimTypes.Name` (= eShop username, which is the login email) and `ClaimTypes.Role`; there is no id/sub/email claim | `src/Infrastructure/Identity/IdentityTokenClaimService.cs` |
| Tests: `tests/PublicApiIntegrationTests` (WebApplicationFactory via `ProgramTest.cs`, `ApiTokenHelper.cs` mints tokens, `appsettings.test.json` supplies `UseOnlyInMemoryDatabase`); unit tests in `tests/UnitTests` | `tests/PublicApiIntegrationTests/ProgramTest.cs` |
| Target `net8.0`, central package management (`Directory.Packages.props`), `Nullable enable` in PublicApi | `src/PublicApi/PublicApi.csproj` |

No local persistence is needed: Maxio is the system of record; the link is `customer.reference` = eShop username (task allows this).

## 1. Scope & sequence

1. Config + client: bind `Maxio:` section (ApiKey, Subdomain, ProductFamilyHandle, BaseUrl optional); register `MaxioAdvancedBillingClient`; fail-fast validation. (no SDK op)
2. `GET /api/subscription-plans` -> `ProductFamilies.ListProductsForProductFamily` (family `handle:{Maxio:ProductFamilyHandle}`), paged; map to plan DTO (handle, name, price, interval).
3. Ensure customer (shared service used by Subscribe): `Customers.ReadCustomerByReference` -> if 404 `Customers.CreateCustomer` -> on 422/failure re-`ReadCustomerByReference`.
4. `POST /api/subscriptions` {planHandle?}: validate handle against step 2 list; ensure customer (3); `Customers.ListCustomerSubscriptions` to settle repeat; else `Subscriptions.CreateSubscription` (product_handle + customer_reference); confirm with `Subscriptions.ReadSubscription`; return plan/price/state/next billing.
5. `GET /api/my-subscriptions` -> `Customers.ReadCustomerByReference` (404 -> empty list, no create) -> `Customers.ListCustomerSubscriptions`.
6. `POST /api/subscriptions/{subscriptionId}/switch` {planHandle}: `Subscriptions.ReadSubscription` (ownership), validate handle against step 2 list, `SubscriptionProducts.MigrateSubscriptionProduct`.
7. `POST /api/subscriptions/{subscriptionId}/cancel`: `Subscriptions.ReadSubscription` (ownership), `SubscriptionStatus.CancelSubscription` (no schedule options = immediate cancel, rule `cancelSubscription.3`).
8. Tests (stubbed `HttpClient` per `dotnet-testing`) + user-secrets documentation in `src/PublicApi/README.md`.

Not used: component `api-call` (metered component; not subscribed by this scope; no usage reporting asked). Webhooks: not in scope.

## 2. CONTRACT SHEET

⚠ Signatures are generated code, verbatim: each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
⚠ Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Common tail of every signature: `, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default)`; each op also has `{Op}AsResult` (no-throw for error statuses). All source files below are relative to `sdk/dotnet/src/MaxioAdvancedBilling/`. Namespaces: records `MaxioAdvancedBilling.Models`, enums `MaxioAdvancedBilling.Models.Enums`, requests `MaxioAdvancedBilling.Requests.<Controller>`, errors `MaxioAdvancedBilling.Errors`, `RawError` is `MaxioAdvancedBilling.Core.ErrorResponse.RawError`, `ApiException<T>` is `MaxioAdvancedBilling.Core.Exceptions.ApiException<T>`.

| Controller property | Method signature | Request record (`MaxioAdvancedBilling.Requests.<X>`) members | Body model (wire) | Response envelope + fields read | Error case | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies` | `ListProductsForProductFamily(ListProductsForProductFamilyRequest request, ...)` -> `IReadOnlyList<ProductResponse>` | `Requests.ProductFamilies.ListProductsForProductFamilyRequest`: `ProductFamilyId: string, required` ("id or handle prefixed `handle:`"); `Page: int =1`; `PerPage: int =20 (max 200)`; `IncludeArchived: bool?` (leave unset: archived plans must not be offered) | none | each `ProductResponse.Product` (`product`, required) -> `Models.Product`: `Id (id): int?`, `Handle (handle): string?`, `Name (name): string?`, `Description (description): string?`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): IntervalUnit?`, `ArchivedAt (archived_at): DateTimeOffset?` | A: `ApiException<Errors.ListProductsForProductFamilyError>`; `TryGetString(out string?)` [404], `TryGetRawError` fallback | page/per_page (map lists `page`,`per_page`; no SDK helper): loop `Page++` until a page returns fewer than `PerPage` | map/operations/ProductFamilies.md; Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs; Models/ProductResponse.cs; Models/Product.cs |
| `client.Customers` | `ReadCustomerByReference(ReadCustomerByReferenceRequest request, ...)` -> `CustomerResponse` | `Requests.Customers.ReadCustomerByReferenceRequest`: `Reference: string, required` (query `reference`) | none | `CustomerResponse.Customer` (`customer`, required) -> `Models.Customer`: `Id (id): int?`, `Reference (reference): string?`, `Email (email): string?` | B: `ApiException<Core.ErrorResponse.RawError>` (`.Error.StatusCode` 404 = absent) | none | map/operations/Customers.md; Models/CustomerResponse.cs; Models/Customer.cs |
| `client.Customers` | `CreateCustomer(CreateCustomerOperationRequest request, ...)` -> `CustomerResponse` | `Requests.Customers.CreateCustomerOperationRequest`: `Body: CreateCustomerRequest?` (nothing marked required; the body is mandatory in practice) | `Models.CreateCustomerRequest`: `Customer (customer): CreateCustomer, required` -> `FirstName (first_name): string, required`; `LastName (last_name): string, required`; `Email (email): string, required`; `Reference (reference): string?` (set = eShop username). Left out: address/vat/tax/locale/organization etc. (rules createCustomer.2-.9: not sent so no 422 from them; `organization` defaults to first+last name, `surcharging` defaults true: silent, accepted) | `CustomerResponse.Customer.Id` | A: `ApiException<Errors.CreateCustomerError>`; `TryGetCustomerErrorResponseModel(out Models.CustomerErrorResponseModel?)` [422], `TryGetRawError` | none | map/operations/Customers.md; Models/CreateCustomerRequest.cs; Models/CreateCustomer.cs |
| `client.Customers` | `ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, ...)` -> `IReadOnlyList<SubscriptionResponse>` | `Requests.Customers.ListCustomerSubscriptionsRequest`: `CustomerId: int, required` | none | each `SubscriptionResponse.Subscription` (`subscription`, **optional `Subscription?`**) -> `Models.Subscription`: `Id (id): int?`, `State (state): SubscriptionState?`, `Product (product): Product?` (null on component-built subs), `Customer (customer): Customer?`, `ProductPriceInCents (product_price_in_cents): long?`, `NextAssessmentAt (next_assessment_at): DateTimeOffset?`, `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?`, `CanceledAt (canceled_at): DateTimeOffset?`, `CancelAtEndOfPeriod (cancel_at_end_of_period): bool?`, `CurrentBillingAmountInCents (current_billing_amount_in_cents): long?` | B: `ApiException<RawError>` | the record has no page/per_page members and the page has no Pagination bullet: single response | map/operations/Customers.md; Requests/Customers/ListCustomerSubscriptionsRequest.cs; Models/Subscription.cs |
| `client.Subscriptions` | `CreateSubscription(CreateSubscriptionOperationRequest request, ...)` -> `SubscriptionResponse` | `Requests.Subscriptions.CreateSubscriptionOperationRequest`: `Body: CreateSubscriptionRequest?` | `Models.CreateSubscriptionRequest`: `Subscription (subscription): CreateSubscription, required`. `CreateSubscription` has no required members; carry: `ProductHandle (product_handle): string?` (the plan), `CustomerReference (customer_reference): string?` (the eShop username; or `CustomerId (customer_id): int?`; rule createSubscription "none of customer_id/customer_reference/customer_attributes -> refused"). Left out deliberately: `PaymentProfileId/CreditCardAttributes/PaymentProfileAttributes/BankAccountAttributes` (task: payment method not required), `PaymentCollectionMethod`, `NextBillingAt`, `CalendarBilling`, `Components`, `CouponCode`, `Reference` (subscription ref), trial fields. Body has NO uniqueness_token member | `Subscription`: fields above | A: `ApiException<Errors.CreateSubscriptionError>`; `TryGetErrorListResponseModel(out Models.ErrorListResponseModel?)` [422], `TryGetRawError` | none | map/operations/Subscriptions.md; Models/CreateSubscriptionRequest.cs; Models/CreateSubscription.cs |
| `client.Subscriptions` | `ReadSubscription(ReadSubscriptionRequest request, ...)` -> `SubscriptionResponse` | `Requests.Subscriptions.ReadSubscriptionRequest`: `SubscriptionId: int, required`; `Include` optional (unused) | none | as above (`Subscription?` optional; `Customer.Reference` is the ownership check; `Product.Handle`, `Product.PriceInCents`, `State`, `NextAssessmentAt`) | B: `ApiException<RawError>` (404 = unknown id) | none | map/operations/Subscriptions.md |
| `client.SubscriptionProducts` | `MigrateSubscriptionProduct(MigrateSubscriptionProductRequest request, ...)` -> `SubscriptionResponse` | `Requests.SubscriptionProducts.MigrateSubscriptionProductRequest`: `SubscriptionId: int, required`; `Body: SubscriptionProductMigrationRequest?` | `Models.SubscriptionProductMigrationRequest`: `Migration (migration): SubscriptionProductMigration, required` -> `ProductHandle (product_handle): string?` (carry; rule: neither product_id nor product_handle -> refused), `PreservePeriod (preserve_period): bool? =false`, `ProductPricePointHandle`/`ProductPricePointId`/`IncludeTrial`/`IncludeInitialCharge`/`IncludeCoupons`/`Proration` left out (defaults apply; new product's default price point is used) | `SubscriptionResponse.Subscription.Product.Handle`, `.State` | A: `ApiException<Errors.MigrateSubscriptionProductError>`; `TryGetErrorListResponseModel` [422], `TryGetRawError` | none | map/operations/SubscriptionProducts.md; Models/SubscriptionProductMigrationRequest.cs; Models/SubscriptionProductMigration.cs |
| `client.SubscriptionStatus` | `CancelSubscription(CancelSubscriptionRequest request, ...)` -> `SubscriptionResponse` | `Requests.SubscriptionStatus.CancelSubscriptionRequest`: `SubscriptionId: int, required`; `Body: CancellationRequest?` (leave null = immediate cancel; schedule options need a site feature, rules cancelSubscription.1/.3) | none sent (`CancellationRequest.Subscription (subscription): CancellationOptions, required` only if a reason is sent: `ReasonCode (reason_code)` <=255, `CancellationMessage` <=65535) | `Subscription.State`, `.CanceledAt` | A: `ApiException<Errors.CancelSubscriptionError>`; `TryGetNoContent(out RawError?)` [404], `TryGetCancelSubscriptionErrorResponse(out Models.AnyOf.CancelSubscriptionErrorResponse?)` [422, includes "already canceled", rule cancelSubscription.8], `TryGetRawError` | none | map/operations/SubscriptionStatus.md |

Ids (`SubscriptionId`, `CustomerId`) are `int` in the SDK; route `{subscriptionId}` must be `int`.

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| A plan handle accepted by subscribe must be one the app offers (non-archived product in the configured family), not merely an existing Maxio product | `CreateSubscription` (`product_handle`) <- `ListProductsForProductFamily` | in the subscribe handler, before `CreateSubscription`: read the plan list (step 2 member) and reject (400) a handle absent from it |
| A plan handle accepted by switch must be one the app offers | `MigrateSubscriptionProduct` (`product_handle`) <- `ListProductsForProductFamily` | before `MigrateSubscriptionProduct`, same plan-list read |
| A subscription id acted on (switch/cancel) must be one the caller owns: id came from this app's own earlier result for that user | `MigrateSubscriptionProduct`, `CancelSubscription` <- `ReadSubscription` (its `Customer.Reference` == token `ClaimTypes.Name`) and, for listing, `ListCustomerSubscriptions` | before every write; non-owner and unknown id both answer 404 |
| The customer reference used on `CreateSubscription`/`CreateCustomer` must be the one derived from the token, never request input | `CreateCustomer`/`CreateSubscription` <- JWT `ClaimTypes.Name` (the only identity claim in `IdentityTokenClaimService`) | in the shared ensure-customer service; request DTOs carry no user field |

### Enum values needed

`Models.Enums.SubscriptionState` (open string enum; static members): `Pending`, `Trialing`, `Assessing`, `Active`, `SoftFailure`, `PastDue`, `Suspended`, `Canceled`, `Expired`, `Paused`, `Unpaid`, `TrialEnded`, `OnHold`, `AwaitingSignup`, `FailedToCreate`. Compare with `==`/`Match`, never `switch` on literals; "no longer active" = state `Canceled` (a cancel at once; a scheduled cancel is not used). Source: Models/Enums/SubscriptionState.cs.

### Client construction / auth / server

- `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBillingClientOptions)`; DI: `services.AddMaxioAdvancedBillingClient(options => ...)` (`ServiceCollectionExtensions`, namespace per `dotnet-client-initialization`).
- Auth: HTTP Basic; `options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }` (sdk-map Servers & auth).
- Environment: `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` default; operations here are all on server group `Production` (`https://{site}.chargify.com`), `{site}` from `options.Server.Production.Us.Site` = `Maxio:Subdomain`. The `Ebb` group is not touched.
- `Maxio:BaseUrl` set: assign `options.Server.Production.Us.BaseUrl = <value>` verbatim. The field is a URL template (`"https://{site}.chargify.com"`); a value without `{site}` is used as-is (UNVERIFIED: confirm in `Servers/ProductionOptions.cs`/`UrlTemplate` that a template with no variable renders verbatim, and trailing-slash handling).
- Per-call knobs: `MaxioAdvancedBilling.Core.RequestOptions { MaxRetries (int?), Timeout (TimeSpan?), Headers, Hooks, LogLevel }`; `RetryOptions.Disabled()` exists on the client option (`Core/Configuration/RetryOptions.cs`, namespace `MaxioAdvancedBilling.Core.Configuration`).

## 3. Trap notes

| Step | Hazard | Pointer |
| --- | --- | --- |
| Client registration | HttpClient ownership/lifetime and the options object being captured once when the singleton is first resolved | MUST load maxio:dotnet-client-initialization |
| Credentials | `BasicAuth` password is a fixed value, not a secret; a blank-but-set credential counts as configured and is only a 401 later | MUST load maxio:dotnet-authentication |
| Every call | request-record shape, optional-vs-required ids, the paged list's behaviour at its cap | MUST load maxio:dotnet-calling-endpoints |
| Building bodies | open enums, `Optional` wrappers, `Subscription?` nullability on the response envelope, wire names | MUST load maxio:dotnet-models |
| All catch blocks | which exceptions reach a catch around a call, typed vs raw errors, 404 shapes differ per op | MUST load maxio:dotnet-error-handling |
| Writes and timeouts | the default retry set resends non-GET calls on some failures; what `Timeout` bounds is not the whole call | MUST load maxio:dotnet-configuration-resilience |
| Ensure customer / subscribe repeats | a repeat of a create must settle through a read, and the same read after an ambiguous failure | MUST load maxio:dotnet-configuration-resilience |
| Tests | stubbing the HTTP seam and asserting the outgoing request | MUST load maxio:dotnet-testing |

## 4. REQUIRED READING (load all before implementation)

- maxio:dotnet-error-handling · every catch around SDK calls
- maxio:dotnet-client-initialization · DI registration, HttpClient
- maxio:dotnet-authentication · BasicAuth wiring + startup check
- maxio:dotnet-calling-endpoints · all 8 operations
- maxio:dotnet-models · request bodies, `Subscription?` envelope, open enums
- maxio:dotnet-configuration-resilience · retries, timeout budget, base URL, ambiguous writes
- maxio:dotnet-testing · tests with stubbed HttpClient

Hazard row (verbatim): a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Bind `Maxio:` section via an options class (`IOptions`) validated at startup (`ValidateOnStart`): `ApiKey` and `Subdomain` and `ProductFamilyHandle` non-blank (all three; `BaseUrl` optional). Env aliases map `MAXIO_API_KEY`->`Maxio:ApiKey`, `MAXIO_SITE_SUBDOMAIN`->`Maxio:Subdomain`, `MAXIO_DEFAULT_PRODUCT_FAMILY`->`Maxio:ProductFamilyHandle` (and `Maxio:BaseUrl` if the task's optional override is set) in code, since the default env-to-config mapper would not read those names. Do NOT rely on the SDK's own `MAXIO_ADVANCED_BILLING_BASIC_AUTH_*` variables: set `BasicAuth` in code (code wins) from the bound options. The SDK only checks presence at call time (`AuthSchemeException`), so the host's own check is what prevents first-call failure. YOUR CALL — not in the map: existing `PublicApiIntegrationTests` boot `Program` with only `appsettings.test.json`; the fail-fast check would break them unless test config supplies dummy values. |
| 2 | Secret sourcing & rotation | `Maxio:ApiKey` from .NET user-secrets in dev (`UserSecretsId` already in `PublicApi.csproj`), env/host config elsewhere; never in repo or appsettings. Options object is built once when the client singleton is first resolved; a rotated key needs a process restart (accepted; `BasicAuthProvider` exists for per-request lookup if restart-free rotation becomes a requirement). |
| 3 | Total timeout budget | Client `Timeout` is per attempt (default 100 s); reads retry up to 3 times so a read can run several multiples. Plan: client `Timeout` ~10 s, reads keep retries (default `MaxRetries` 3), writes retries off (row 4), and every endpoint passes `HttpContext.RequestAborted` as `cancellationToken` plus an overall per-request `CancellationTokenSource` budget of ~30 s enforced in the Maxio service layer, because Subscribe chains up to 4 calls. Exact semantics: dotnet-configuration-resilience. |
| 4 | Writes go out once | One shared `static readonly MaxioAdvancedBilling.Core.RequestOptions WriteOnce = new() { MaxRetries = 0 }` held in the Maxio service class; passed to `CreateCustomer`, `CreateSubscription`, `MigrateSubscriptionProduct`, `CancelSubscription`. Reads pass nothing. |
| 5 | Idempotency & ambiguous writes | No real key on any of the 4 writes: request records carry no idempotency/uniqueness member (the `uniqueness_token` the business docs describe is not a member of `CreateSubscriptionRequest`; the SDK's `Idempotency-Key` header is a fresh GUID per call and is not a key). Each is reconciled by a read (REPEATS). |
| 6 | Observability | Log at Information: operation name, caller username hash-free reference, Maxio subscription id, outcome (created / reused / switched / canceled). Warning: 404/422 from Maxio. Error: unexpected `SdkException`/`ApiException`. Correlation: the `BaseMessage.CorrelationId()` of the request DTO is logged with every line; provider error bodies (`ErrorListResponseModel`, `RawError.ReadAsString()`) are logged truncated; no Maxio request id header is documented in the map (UNVERIFIED: check response `Headers` on `ApiException` at implementation if one exists). Provider text is never returned to the client (ExceptionMiddleware would echo `ex.Message`): translate to own exceptions/ProblemDetails. |
| 7 | Sensitive data | Scope carries customer email and name (PII), no card data (no payment attributes are sent). `LogRequestBody` stays off, `LoggerFactory` assigned explicitly (DI extension supplies the container's), so `MAXIO_ADVANCED_BILLING_LOG=trace` cannot force body logging; our own logs never echo request bodies. |
| 8 | Environment selection | Server group `Production` only (`https://{site}.chargify.com` for `Us`; `Eu` template is `https://{site}.ebilling.maxio.com`); `Ebb` untouched. The SDK declares no sandbox environment: test traffic is isolated by site, i.e. `Maxio:Subdomain` = `cp-exp-1` (sandbox site) in dev/test; production deployment sets its own subdomain and key; `Maxio:BaseUrl` overrides the whole base verbatim (e.g. for a mock). |
| 9 | Repeats & races | See REPEATS. |
| 10 | Partial results | See PAGED READS. |
| 11 | Unknown outcomes | See REPEATS. |

**REPEATS**

| Write | The read that settles it | Where in the code |
| --- | --- | --- |
| `CreateCustomer` (ensure customer) | `ReadCustomerByReference(reference = username)` before the write; after a 422 "already exists" (rule createCustomer.1), a timeout, or a dropped connection, `ReadCustomerByReference` again; use that customer for every caller | `MaxioSubscriptionService.EnsureCustomerAsync` / `FindCustomerIdAsync` |
| `CreateSubscription` (subscribe) | `ListCustomerSubscriptions(CustomerId)` before the write: a subscription whose `Product.Handle` equals the requested handle and whose `State` is not `Canceled`/`Expired` (and not `FailedToCreate`) means the user already holds it: return it as success with HTTP 200 (first creation: 201). Same read again after a timeout/dropped connection/refusal. Additionally a per-user in-process `SemaphoreSlim` keyed by username serialises concurrent double clicks within one instance | `MaxioSubscriptionService.SubscribeAsync` (`FindHeldAsync` before and after the write; striped `Locks`) |
| `MigrateSubscriptionProduct` (switch) | `ReadSubscription`: if `Product.Handle` already equals the target handle -> return success without calling; same read after an ambiguous failure or a 422 | `MaxioSubscriptionService.SwitchAsync` (`ReadOwnedAsync` before and after) |
| `CancelSubscription` (cancel) | `ReadSubscription`: if `State` is already `Canceled` -> success without calling; same read after ambiguous failure or 422 "already canceled" | `MaxioSubscriptionService.CancelAsync` (`ReadOwnedAsync` before and after) |

**PAGED READS**

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` (plans) | `PerPage` max 200; loop pages until a short page; own safety cap of 10 pages | the plan list response carries a `Truncated` boolean (set true if the page cap is hit; handlers that validate handles fail closed with 503 rather than use a partial list) | `MaxioSubscriptionService.ReadPlansAsync` (10-page cap; `PlanCatalog.Truncated`; callers validating a handle fail closed with 503 in `RequireOfferedPlan`) |
| `ListCustomerSubscriptions` (my-subscriptions, repeat check) | request record has no paging members, so no caller-visible cap is documented; whether the server truncates is UNVERIFIED | none can be set from the map; repeat-check uses it as complete and defensively re-reads via `ReadSubscription` for ids; if live traffic shows truncation, switch to `Subscriptions.ListSubscriptions` with `CustomerId` + `Page/PerPage` | `MaxioSubscriptionService.ListMineAsync`; no cap is documented, taken as complete |

## 6. Assumptions & Blockers

Blockers: none that stop planning.

Business-rule flags (expected Maxio refusals, not blockers unless seen live):
- Rule `createSubscription` ("paid product or billable component with no payment method is refused"): the task states these plans do not require a payment method, so the plan sends none. If the sandbox answers 422 for `eshop-pro` ($299/mo) the flow cannot complete without a payment profile; surface to the user then (UNVERIFIED until live).
- Rule `migrateSubscriptionProduct`: refuses a switch to the current product, a non-active/non-trialing subscription, and a balance with no card on file ("No credit card was on file for the $X balance", 422). Switching `basic-plan` -> `eshop-pro` with a charge could hit that; `preserve_period=false` (default) resets the period and charges the full new price.

Decisions settled in code:
1. Ownership failure and unknown id both answer 404: `MaxioSubscriptionService.ReadOwnedAsync`.
2. Customer name derived from the email local part (`DeriveName`); email = `ApplicationUser.Email` via `UserManager`, else the username.
3. Several subscriptions per user; dedupe per (user, plan handle) in `FindHeldAsync`. Omitted `planHandle` falls back to optional `Maxio:DefaultPlanHandle`, else 400.
4. Switch uses Maxio's default `preserve_period` (not sent).
5. Cross-instance double click: striped in-process locks plus the settling read; a multi-instance race is an accepted residual risk (no new infra).
6. Fail-fast `ValidateOnStart` on `Maxio:` keys; test `appsettings.test.json` supplies placeholder (non-secret) values.
7. SDK referenced via `ProjectReference` with overridable `MaxioSdkProject` property in `PublicApi.csproj`.
8. Own DTOs (`SubscriptionDto`, `SubscriptionPlanDto`); next billing = `NextAssessmentAt` else `CurrentPeriodEndsAt`.
9. Live finding: the sandbox refused subscribe with 422 "No payment method was on file" when no collection method was sent. Fix: `payment_collection_method` = `remittance` (new optional `Maxio:PaymentCollectionMethod`, default `remittance`), `ToCollectionMethod`.

Assumptions: eShop username == Maxio customer `reference` (task-endorsed; unique per user); plan list = non-archived products of family `handle:<Maxio:ProductFamilyHandle>`; "no longer active" after cancel = `State == Canceled`.
