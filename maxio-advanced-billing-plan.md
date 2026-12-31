# Maxio Advanced Billing: subscription billing on eShopOnWeb PublicApi

SDK root (plugin-relative): `sdk/dotnet/`. All source paths below are relative to it.

## 1. Scope and sequence

| # | Step | Operations |
| --- | --- | --- |
| 1 | Environment: `global.json` `rollForward: latestMajor`; run with `DOTNET_ROLL_FORWARD=Major`, `UseOnlyInMemoryDatabase=true`. Load the Maxio secrets into PublicApi user-secrets from the `MAXIO_*` env vars without printing them (`UserSecretsId` already in `src/PublicApi/PublicApi.csproj`) | none |
| 2 | SDK reference: `dotnet add src/PublicApi/PublicApi.csproj reference <plugin-root>/sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` | none |
| 3 | `Maxio:` settings type (`ApiKey`, `Subdomain`, `ProductFamilyHandle`, `BaseUrl`), startup validation, DI registration of the client | client construction |
| 4 | Claim entities in `CatalogContext` (EF config and migration) | none |
| 5 | Billing service (the one class that fronts the SDK): list plans | `ListProductsForProductFamily` |
| 6 | Ensure customer (lookup, then claim, then create) | `ReadCustomerByReference`, `CreateCustomer` |
| 7 | Subscribe: validate plan, ensure customer, claim, check provider for an existing live subscription, create, settle unknowns | `ListProductsForProductFamily`, `ListCustomerSubscriptions`, `CreateSubscription`, `FindSubscription` |
| 8 | My subscriptions (provider is the source of truth) | `ReadCustomerByReference`, `ListCustomerSubscriptions` |
| 9 | Endpoints in `src/PublicApi/SubscriptionEndpoints/`: `GET api/subscription-plans`, `POST api/subscriptions`, `GET api/my-subscriptions`; error mapping | none |
| 10 | Tests (stubbed `HttpClient`), build, live sandbox verification | all |

Project conventions (pattern, then one exemplar to imitate):

| Convention | Exemplar |
| --- | --- |
| Minimal-API endpoint: `IEndpoint<...>` with `AddRoute`; services passed as lambda parameters; `.Produces<>()`, `.WithTags()` | `src/PublicApi/CatalogBrandEndpoints/CatalogBrandListEndpoint.cs` |
| JWT auth: `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]` on the lambda (the scheme must be named; `AddIdentity` also registers cookies) | `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` |
| Request/response DTOs derive `BaseRequest` / `BaseResponse(CorrelationId)` | `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.CreateCatalogItemRequest.cs` |
| Errors: `ExceptionMiddleware`; `DuplicateException` maps to 409; anything else is 500 with `exception.Message` | `src/PublicApi/Middleware/ExceptionMiddleware.cs` |
| Persistence: `EfRepository<T>` over `CatalogContext`, `T : IAggregateRoot`, EF config classes | `src/Infrastructure/Data/Config/BasketConfiguration.cs` |
| Endpoint tests: MSTest + `WebApplicationFactory<Program>` | `tests/PublicApiIntegrationTests/ProgramTest.cs` |

App facts read from code that bear on the design:

- The JWT carries only `ClaimTypes.Name` and roles. The name is the string typed at login, not the stored one (`src/Infrastructure/Identity/IdentityTokenClaimService.cs`, `AuthenticateEndpoint.cs`). Resolve the user with `UserManager<ApplicationUser>.FindByNameAsync` and derive the Maxio reference from the stored `UserName`, or two casings make two customers.
- `ApplicationUser.Id` is regenerated on every in-memory run, so it must not be the Maxio customer reference.
- `ApplicationUser` seed data has no first or last name.
- `tests/FunctionalTests/PublicApi/ApiTestFixture.cs` runs the host in environment `Testing` (no user-secrets). A fail-fast on `Maxio:` settings breaks it and, on a clean machine, `PublicApiIntegrationTests`, unless those hosts supply placeholder (non-secret) values.

## 2. CONTRACT SHEET

> WARNING: signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
> WARNING: every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Every operation also takes `MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default` after the request record. All operations below are server group `Production`, auth `options.BasicAuth`.

### 2.1 Operations

| Operation (controller property) | Signature and request record | Body model (wire name) | Response and fields read | Error case | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies.ListProductsForProductFamily` | `ListProductsForProductFamily(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest request, ...)`; `ProductFamilyId: string` (required; id, or `handle:<handle>`, so send `"handle:" + Maxio:ProductFamilyHandle`), `Page: int` = 1, `PerPage: int` = 20 (max 200), `IncludeArchived: bool?` (leave unset) | none | `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>`; each `.Product` (required) of `MaxioAdvancedBilling.Models.Product`: `Id` int?, `Name` string?, `Handle` string?, `Description` string?, `PriceInCents` long?, `Interval` int?, `IntervalUnit` IntervalUnit?, `TrialInterval` int?, `InitialChargeInCents` long?, `RequireCreditCard` bool?, `ArchivedAt` DateTimeOffset? | A: `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`; `TryGetString(out string?)` [404], `TryGetRawError` [other] | page/per_page, caller-driven | `map/operations/ProductFamilies.md`, request record, `Product.cs`, `ProductResponse.cs` |
| `client.Customers.ReadCustomerByReference` | `ReadCustomerByReference(MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest request, ...)`; `Reference: string` (required) | none | `MaxioAdvancedBilling.Models.CustomerResponse` `.Customer` (required): `Id` int?, `Reference` string?, `Email` string? | B: `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; `ex.Error.StatusCode` | none | `map/operations/Customers.md`, `CustomerResponse.cs`, `Customer.cs`. "Not found" = 404 is UNVERIFIED: treat 404 as absent, every other status as failure |
| `client.Customers.CreateCustomer` | `CreateCustomer(MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest request, ...)`; `Body: CreateCustomerRequest?` (set it) | `MaxioAdvancedBilling.Models.CreateCustomerRequest { required Customer (customer): CreateCustomer }`; `CreateCustomer`: `required FirstName (first_name)`, `required LastName (last_name)`, `required Email (email)` all string; `Reference (reference)` string? (set it; unique per customer) | `CustomerResponse.Customer.Id` int? (guard null) | A: `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`; `TryGetCustomerErrorResponseModel(out CustomerErrorResponseModel?)` [422], `TryGetRawError` [other]. `Errors (errors)` is `MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse?`: `TryGetCustomerError` (`.Customer` string?), `TryGetListOfString`, `TryGetUnknown` | none | `map/operations/Customers.md`, `CreateCustomer.cs`, `CustomerErrorResponseModel.cs`, `Api/Customers.cs` remarks (one customer per reference) |
| `client.Customers.ListCustomerSubscriptions` | `ListCustomerSubscriptions(MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest request, ...)`; `CustomerId: int` (required) | none | `IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>`; each `.Subscription` (nullable), fields in 2.2 | B: `ApiException<RawError>` | none offered (one call returns the list) | `map/operations/Customers.md`, `SubscriptionResponse.cs` |
| `client.Subscriptions.CreateSubscription` | `CreateSubscription(MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest request, ...)`; `Body: CreateSubscriptionRequest?` (set it) | `MaxioAdvancedBilling.Models.CreateSubscriptionRequest { required Subscription (subscription): CreateSubscription }`; `CreateSubscription` marks nothing required. Set: `ProductHandle (product_handle)` string?, `CustomerId (customer_id)` int?, `Reference (reference)` string? (app's subscription reference). Conditional: `PaymentCollectionMethod (payment_collection_method)` `MaxioAdvancedBilling.Models.Enums.CollectionMethod?` (see note). Left out: `ProductId`, `CustomerReference`, `CustomerAttributes`, `ProductPricePointHandle/Id`, all payment-profile members, `Components`, coupons, billing dates | `SubscriptionResponse.Subscription` (nullable: null on success = unknown outcome) | A: `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`; `TryGetErrorListResponseModel(out ErrorListResponseModel?)` [422] (`Errors (errors)`: `IReadOnlyList<string>`, required), `TryGetRawError` [other] | none | `map/operations/Subscriptions.md`, `CreateSubscription.cs`, `ErrorListResponseModel.cs`, `Api/Subscriptions.cs` remarks |
| `client.Subscriptions.FindSubscription` | `FindSubscription(MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest request, ...)`; `Reference: string?` (always set it) | none | `SubscriptionResponse.Subscription` | A: `ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`; `TryGetNoContent(out RawError?)` [404], `TryGetRawError` [other] | none | `map/operations/Subscriptions.md`, `FindSubscriptionError.cs` |

`CreateSubscription` payment note (verified on the sandbox): without `PaymentCollectionMethod` a priced plan with no payment profile returns 422 "No payment method was on file". `CollectionMethod.Remittance` is accepted. It is also accepted for a plan whose `RequireCreditCard` is true, which would get round that setting, so `MaxioBillingGateway.CreateSubscriptionAsync` sends `Remittance` only when the plan does not require a payment method.

### 2.2 `MaxioAdvancedBilling.Models.Subscription` fields read (`Models/Subscription.cs`)

| C# (wire) | Type | Use |
| --- | --- | --- |
| `Id` (`id`) | int? | subscription id returned to caller |
| `State` (`state`) | `MaxioAdvancedBilling.Models.Enums.SubscriptionState?` | state |
| `Reference` (`reference`) | string? | match against claim |
| `ProductPriceInCents` (`product_price_in_cents`) | long? | price; fall back to `Product.PriceInCents` |
| `CurrentBillingAmountInCents` (`current_billing_amount_in_cents`) | long? | amount billed next |
| `Currency` (`currency`) | string? | currency |
| `NextAssessmentAt` (`next_assessment_at`) | DateTimeOffset? | next billing date |
| `CurrentPeriodEndsAt` (`current_period_ends_at`) | DateTimeOffset? | fallback for next billing date |
| `ActivatedAt` / `CreatedAt` | DateTimeOffset? | optional display |
| `CancelAtEndOfPeriod` (`cancel_at_end_of_period`) | bool? | optional display |
| `Product` (`product`) | `MaxioAdvancedBilling.Models.Product?` | `Handle`, `Name`, `Interval`, `IntervalUnit`; may be null |
| `Customer` (`customer`) | `MaxioAdvancedBilling.Models.Customer?` | `Id`, `Reference` |

Every member is optional: a null `State`, `Product` or date is a legal read and must not throw.

### 2.3 CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The plan handle `POST /api/subscriptions` accepts must be the `Handle` of a non-archived product returned for the configured family; send Maxio's returned handle, not the caller's string | `CreateSubscription` ← `ListProductsForProductFamily` | billing service subscribe method, after listing plans and before any claim or `CreateCustomer` / `CreateSubscription`; an unknown handle is a 400/404 to the caller. If the plan list was truncated (PAGED READS) and the handle is not found, report a server-side failure, not "unknown plan" |

No other caller-supplied identifier exists: the customer is derived from the token.

### 2.4 Enum values

| Type (`Models/Enums/`) | Members (wire) |
| --- | --- |
| `SubscriptionState` | `Pending` pending, `FailedToCreate` failed_to_create, `Trialing` trialing, `Assessing` assessing, `Active` active, `SoftFailure` soft_failure, `PastDue` past_due, `Suspended` suspended, `Canceled` canceled, `Expired` expired, `Paused` paused, `Unpaid` unpaid, `TrialEnded` trial_ended, `OnHold` on_hold, `AwaitingSignup` awaiting_signup |
| `CollectionMethod` | `Automatic` automatic, `Remittance` remittance, `Prepaid` prepaid, `Invoice` invoice |
| `IntervalUnit` | `Day` day, `Month` month |

The enum's own docs class canceled, expired, failed_to_create, on_hold, suspended and trial_ended as end-of-life states. Which states block a new subscribe, as decided in `BillingSubscription.IsLiveState`: canceled, expired, failed_to_create and trial_ended do not block; every other value, including unknown or null, blocks.

### 2.5 Client, auth and server facts

| Fact | Detail | Source |
| --- | --- | --- |
| Registration | `services.AddMaxioAdvancedBillingClient(Action<MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions>)` returns `IHttpClientBuilder`; registers a singleton `MaxioAdvancedBilling.MaxioAdvancedBillingClient`. The callback gets no `IServiceProvider` (capture the bound settings) and runs once, on first resolution | `ServiceCollectionExtensions.cs` |
| Auth | `options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }` | `sdk-map.md`, `BasicAuthCredentials.cs` |
| Environment | `options.Environment`: `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (default) or `.Eu` | `Servers/ServerEnvironment.cs` |
| Site | `options.Server.Production.Us.Site = <Maxio:Subdomain>` (or `.Eu.Site`); the default is the literal `"subdomain"` | `Servers/ProductionOptions.cs` |
| Base URL override | when `Maxio:BaseUrl` is non-blank: `options.Server.Production.Us.BaseUrl = <value>` verbatim (on whichever environment is selected) | `sdk-map.md`, `Servers/ProductionOptions.cs` |
| Options types | `options.Server` is `MaxioAdvancedBilling.ServerOptions`; `options.Retry` is `MaxioAdvancedBilling.Core.Configuration.RetryOptions`; `options.Timeout` is per attempt; per call `MaxioAdvancedBilling.Core.RequestOptions { MaxRetries, Timeout }` | `MaxioAdvancedBillingClientOptions.cs`, `Core/RequestOptions.cs` |
| Exceptions | `MaxioAdvancedBilling.Core.Exceptions`: `SdkException`, `ApiException`, `ApiException<TError>`, `ResponseDeserializationException`, `SdkConnectionException`, `SdkTimeoutException`, `AuthSchemeException` | `sdk-map.md` |
| Package graph | The SDK uses its own central package versions; a net8.0 consumer gets the `netstandard2.0` build, which pulls `System.Text.Json` 10.0.16 and `Microsoft.Extensions.*` 10.0.8. `ApplicationCore` pins `System.Text.Json` 8.0.3 directly, so referencing the SDK from there can fail restore with a downgrade error. Reference it from `PublicApi` and keep SDK types out of `ApplicationCore` | `Directory.Packages.props` (SDK and repo), SDK `.csproj` |

## 3. Trap notes

- Step 3: a missing or blank `Maxio:` value surfaces late, or calls a default host, unless startup rejects it. MUST load `maxio-advanced-billing:dotnet-authentication`
- Step 3: the registered client's lifetime interacts with `HttpClient` handler rotation and DNS. MUST load `maxio-advanced-billing:dotnet-client-initialization`
- Step 3: where the server override lives, and which environment's override is read, decides whether `Maxio:BaseUrl` takes effect at all. MUST load `maxio-advanced-billing:dotnet-configuration-resilience`
- Step 5: what `Timeout` actually bounds, and what the default retry policy does to a request-path call. MUST load `maxio-advanced-billing:dotnet-configuration-resilience`
- Step 5: the plan list is paged by hand; an unbounded or silently capped loop gives a hung or wrong answer. MUST load `maxio-advanced-billing:dotnet-configuration-resilience`
- Steps 5 to 8: how the request record, `requestOptions` and the cancellation token are passed; a positional token is a compile error. MUST load `maxio-advanced-billing:dotnet-calling-endpoints`
- Steps 6 and 7: which failures still resend a POST, and what a dropped connection says about whether the write happened. MUST load `maxio-advanced-billing:dotnet-configuration-resilience`
- Step 7: whether the HTTP request's abort token may be allowed to cancel a write mid-flight (double-click, closed tab). MUST load `maxio-advanced-billing:dotnet-configuration-resilience`
- Steps 6 to 9: Case A and Case B are mixed across these six operations, and the wrong `catch` type compiles and never matches. MUST load `maxio-advanced-billing:dotnet-error-handling`
- Step 9: `ExceptionMiddleware` echoes `exception.Message`, and SDK messages name the outbound call. MUST load `maxio-advanced-billing:dotnet-error-handling`
- Steps 5 to 8: enums are not C# enums, and a `ToString`, comparison or `switch` written from habit misbehaves. MUST load `maxio-advanced-billing:dotnet-models`
- Step 9: the repo's naming convention suggests DTO names such as `CreateSubscriptionRequest` that already exist in `MaxioAdvancedBilling.Models`; fully qualify or name the app's DTOs differently. MUST load `maxio-advanced-billing:dotnet-models`
- Step 10: the seam for stubbing, which credentials a stubbed client still needs, and when a request body can be read. MUST load `maxio-advanced-billing:dotnet-testing`

## 4. REQUIRED READING (load all before implementation starts)

- `maxio-advanced-billing:dotnet-client-initialization`: step 3
- `maxio-advanced-billing:dotnet-authentication`: step 3
- `maxio-advanced-billing:dotnet-configuration-resilience`: steps 3, 5 to 8
- `maxio-advanced-billing:dotnet-calling-endpoints`: steps 5 to 8
- `maxio-advanced-billing:dotnet-models`: steps 5 to 9
- `maxio-advanced-billing:dotnet-error-handling`: steps 5 to 9
- `maxio-advanced-billing:dotnet-testing`: step 10

Hazard row: a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`). This applies in particular to the 404 of `ListProductsForProductFamily`, which is declared as a bare JSON string.

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Bind `Maxio:` from `IConfiguration` (user-secrets in Development, environment or secret store elsewhere). Host refuses to start (`ValidateOnStart`) when `Maxio:ApiKey` or `Maxio:ProductFamilyHandle` is blank, or when both `Maxio:Subdomain` and `Maxio:BaseUrl` are blank. The message names the key, never a value. Password is the fixed `"x"`. Test hosts supply placeholder values (section 1) |
| 2 | Secret sourcing and rotation | `Maxio:ApiKey` from user-secrets here; never in a repo file. Options are built once on first resolution and captured by the singleton: rotation needs a restart. Restartless rotation is not required |
| 3 | Total timeout budget | `options.Timeout` 10 s per attempt. The billing service applies one linked `CancellationTokenSource` of 30 s per inbound request across all its SDK calls. Reconciliation after a failed write uses its own 10 s token, not linked to the request abort |
| 4 | Retry decision | Reads: client-level `Retry.MaxRetries = 2`. `CreateCustomer` and `CreateSubscription`: `new RequestOptions { MaxRetries = 0 }` on the call. Writes are not cancelled by the inbound request's abort |
| 5 | Idempotency and ambiguous writes | Neither write's request record has a key member. `CreateCustomer`: the natural key is `customer.reference` (one customer per reference, documented); reconcile by `ReadCustomerByReference`. `CreateSubscription`: no documented key; app generates `subscription.reference`, stores it in the claim before the call, reconciles by `FindSubscription`. Uniqueness enforcement of subscription `reference` is UNVERIFIED and is not relied on to reject duplicates |
| 6 | Observability | Warning on each provider failure (`MaxioBillingGateway.LogFailure`): operation name, exception type, HTTP status, trace id and the provider's messages. Warning on unknown outcomes with the claim token or subscription reference (`IAppLogger` has no Error level). Information on the created customer and the resulting subscription (ids only). The typed error models used here declare no provider correlation id |
| 7 | Sensitive data | Request bodies carry name and email. `LogRequestBody` stays off; `LoggerFactory` is the host's (filled by the DI extension, which disarms `MAXIO_ADVANCED_BILLING_LOG`). No card or bank data is sent. Own diagnostics never log request bodies, emails or the API key; if the reference is the username (an email), log the user's internal id or a claim id instead |
| 8 | Environment selection | Only server group `Production` is used (`Ebb` is untouched: no usage events). The SDK declares `Us` and `Eu`, no sandbox environment: test traffic is kept off live data by configuring the sandbox site's `Maxio:Subdomain` and sandbox key. `Us` by default: `https://{site}.chargify.com`; `Maxio:BaseUrl`, when set, replaces it verbatim |
| 9 | Duplicate prevention under concurrency | Both writes: DUPLICATE CLAIMS below, claim rows in `CatalogContext` whose **primary key is the claim key** (not a surrogate `int Id`, not a unique index) |
| 10 | Partial results | Plan list response carries `isTruncated` (true when the page cap is hit) |
| 11 | Unknown outcomes | UNKNOWN OUTCOMES below; settled in the write's `catch`, otherwise the claim is marked Unknown and the next subscribe for that key settles it before writing. Caller gets a "pending, retry" 503 (or 202), never "failed" |
| 12 | Missing local records | Claims may be gone (in-memory restart). Before `CreateCustomer`: `ReadCustomerByReference`. Before `CreateSubscription` (after the claim): `ListCustomerSubscriptions` for a live subscription to the plan handle; if found, record it in the claim and return it. `my-subscriptions` never depends on a local record: `ReadCustomerByReference` (404 = empty list) then `ListCustomerSubscriptions` |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `CatalogContext`, billing-customer claim table, key = customer reference | primary-key insert refused by the store | `catch` around the claim insert: relational provider raises `DbUpdateException`, EF in-memory raises `ArgumentException` (verify with a test; EF behaviour, not from the SDK). Then `ReadCustomerByReference`; if still absent and the claim is recent, 409 (`DuplicateException`) | claim: `SubscriptionService.EnsureCustomerAsync` → `SubscriptionClaimStore.TryAddAsync(BillingCustomerClaim)`; then `IBillingGateway.CreateCustomerAsync` → `MaxioBillingGateway.CreateCustomerAsync` |
| `CreateSubscription` | `CatalogContext`, subscription claim table, key = customer reference + plan handle; holds the generated subscription reference, status, Maxio subscription id | primary-key insert refused by the store | same `catch` shape. Then by claim status: completed: `FindSubscription` and return the existing one (if end-of-life, release and claim again); pending and recent: 409; pending and stale, or unknown: settle by `FindSubscription` first | claim: `SubscriptionService.SubscribeOnceAsync` → `SubscriptionClaimStore.TryAddAsync(SubscriptionClaim)`; then `SubscriptionService.CreateOrAdoptAsync` → `MaxioBillingGateway.CreateSubscriptionAsync` |

Release a claim when the provider definitively refuses (422 or other 4xx) or nothing was sent (`AuthSchemeException`). A claim with no settlement path must expire (stale threshold longer than the 30 s budget). A failed insert leaves the entity tracked in that `DbContext`: detach it or use a fresh scope before further saves.

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` | `PerPage = 200`, stop on a page with fewer than 200 items, hard cap 10 pages | `isTruncated: true` on the `GET /api/subscription-plans` response | `SubscriptionPlanListEndpoint.HandleAsync` sets `ListSubscriptionPlansResponse.IsTruncated` from `MaxioBillingGateway.ListPlansAsync` |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference` | customer reference | `catch (BillingOutcomeUnknownException)` in `SubscriptionService.EnsureCustomerAsync` → `TryFindCustomerAsync`; unsettled claims are looked up again on the next request | `SubscriptionEndpointsTest.ACustomerCreatedBeforeTheConnectionDroppedIsRecovered` |
| `CreateSubscription` | `FindSubscription` (fallback: `ListCustomerSubscriptions` matched on reference or plan handle) | subscription reference stored in the claim | `catch (BillingOutcomeUnknownException)` in `SubscriptionService.CreateOrAdoptAsync` → `TryFindSubscriptionAsync`, else `SubscriptionClaim.MarkUnknown`, settled by `SubscribeOnceAsync` | `SubscriptionEndpointsTest.ASubscriptionCreatedBeforeTheConnectionDroppedIsRecovered`, `...AnUnconfirmedSubscriptionIsNotSentAgainAndIsPickedUpOnceItAppears` |

Unknown also covers: a 5xx on either write, an unreadable 2xx body (`ResponseDeserializationException`), and a success with a null `Subscription` or null `Customer.Id`.

## 6. Assumptions & Blockers

Blockers: none.

Assumptions and open decisions:

1. `POST /api/subscriptions` takes a plan handle in the body. Hard-coding `eshop-pro` as a default would break the "different catalog" requirement. Decided: the handle is required; `CreateSubscriptionEndpoint.HandleAsync` returns 400 without it.
2. `MAXIO_ENVIRONMENT` has no key among the four mandated `Maxio:` keys (its value was not read). Decided: only the four mandated keys; `AddSubscriptionBilling` leaves the environment at `Us`, and an EU site sets `Maxio:BaseUrl`.
3. Customer identity. Decided: `BillingUser.CustomerReference` is the stored `UserName`, trimmed and lower-cased, with no prefix; `BillingUser.ToNewCustomer` derives first and last name from the email.
4. One live subscription per user per plan; holding two different plans is allowed. Decided: per plan, enforced by the key in `SubscriptionClaimConfiguration` and `BillingSubscription.IsLiveFor`.
5. The `api-call` metered component is out of scope: the three endpoints record no usage and attach no components.
6. No payment method is collected. Verified: invoice (`Remittance`) collection is needed (note under 2.1).
7. With `UseOnlyInMemoryDatabase=true` claims are lost on restart and not shared between instances; the provider-side checks cover restart. SQL Server deployments need the EF migration for the claim tables (`dotnet-ef` 8.0.2 is installed).
8. The SDK is a `ProjectReference` into this machine's plugin directory: the solution builds only where the plugin sits at that path (CI and the PublicApi Dockerfile cannot reach it). Say so at handover.

## 7. Source labels

Each row's source is given in its Source column or the sentence beside it: a map page or map-named file under `sdk/dotnet/`, `UNVERIFIED` (only live traffic settles it), or `YOUR CALL — not in the map` (an application decision).
