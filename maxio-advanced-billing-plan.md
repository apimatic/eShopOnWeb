# Maxio Advanced Billing integration plan (.NET SDK `MaxioAdvancedBilling`)

SDK: `sdk/dotnet/` (plugin-relative). Map: `sdk-map.md` + `map/operations/`. Task: `PHASE-BUILD.md`.
Scope: `GET /api/subscription-plans`, `POST /api/subscriptions`, `GET /api/my-subscriptions` on `src/PublicApi`. The metered component `api-call` and usage reporting are not requested and are out of scope.

## 1. Scope & sequence

| # | Step | Operations |
| --- | --- | --- |
| 1 | Make the solution build on this machine (`global.json` roll-forward per the task), then take a baseline restore/build/test | none |
| 2 | Add a project reference to `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`, then restore and build the **whole** solution (see trap T1) | none |
| 3 | `Maxio:` settings (`ApiKey`, `Subdomain`, `ProductFamilyHandle`, `BaseUrl`), startup validation, client DI registration, user-secrets load from the `MAXIO_*` variables | none |
| 4 | Plan catalog: list the products of the configured family; `GET /api/subscription-plans` | `ListProductsForProductFamily` |
| 5 | Claim store: new entity in `CatalogContext` (string primary key), plus a SQL Server migration | none |
| 6 | Subscribe: validate plan handle, claim, ensure customer, check for an existing subscription, create, settle; `POST /api/subscriptions` | `ReadCustomerByReference`, `CreateCustomer`, `ListCustomerSubscriptions`, `CreateSubscription`, `FindSubscription` |
| 7 | `GET /api/my-subscriptions` | `ReadCustomerByReference`, `ListCustomerSubscriptions` |
| 8 | Error translation, tests (stubbed HTTP), placeholder Maxio settings for the existing test hosts, live end-to-end check against the sandbox | all |

Project conventions to imitate (pattern: one exemplar each):

| Pattern | Exemplar |
| --- | --- |
| `IEndpoint<IResult, ...>` with `AddRoute` + `HandleAsync`; scoped services arrive as lambda parameters | `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` |
| JWT protection: `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]` on the lambda | same file (it also adds a role; these routes need none) |
| Request/response classes per endpoint file, deriving `BaseRequest`/`BaseResponse` (correlation id) | `src/PublicApi/CatalogBrandEndpoints/CatalogBrandListEndpoint.ListCatalogBrandsResponse.cs` |
| Error body and exception mapping (`DuplicateException` -> 409) | `src/PublicApi/Middleware/ExceptionMiddleware.cs` |
| EF store, entity configuration, in-memory vs SQL Server switch | `src/Infrastructure/Data/CatalogContext.cs`, `Config/BasketConfiguration.cs`, `src/Infrastructure/Dependencies.cs` |
| Caller identity: the token carries `ClaimTypes.Name` = username (plus roles) and no user id | `src/Infrastructure/Identity/IdentityTokenClaimService.cs` |

## 2. CONTRACT SHEET

**WARNING: signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.**

**WARNING: every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.**

All methods also take `MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default`. All six use server group `Production` and auth `options.BasicAuth`. All have an `...AsResult` sibling. None has an SDK paging helper.

| Controller.method -> return | Request record and members | Body model and fields | Response envelope and fields read | Error | Paging | Source |
| --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies.ListProductsForProductFamily(request)` -> `Task<IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>>` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: `ProductFamilyId: string` required (id, or handle prefixed `handle:`); `Page: int` = 1; `PerPage: int` = 20, max 200; `IncludeArchived: bool?` (leave unset) | none | `ProductResponse.Product` (`product`, required) is `MaxioAdvancedBilling.Models.Product`: `Id (id): int?`, `Name (name): string?`, `Handle (handle): string?`, `Description (description): string?`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): MaxioAdvancedBilling.Models.Enums.IntervalUnit?`, `ArchivedAt (archived_at): DateTimeOffset?`, `RequireCreditCard (require_credit_card): bool?` | A: `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`; `TryGetString(out string?)` [404]; `TryGetRawError(out RawError?)` | page/per_page, loop yourself | `map/operations/ProductFamilies.md`; request record; `Models/Product.cs` |
| `client.Customers.ReadCustomerByReference(request)` -> `Task<MaxioAdvancedBilling.Models.CustomerResponse>` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`: `Reference: string` required (query `reference`) | none | `CustomerResponse.Customer` (`customer`, required) is `MaxioAdvancedBilling.Models.Customer`: `Id (id): int?`, `Reference (reference): string?`, `Email (email): string?` | B: `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; `ex.Error.StatusCode`, `ReadAsString()` | none | `map/operations/Customers.md`; `Models/Customer.cs` |
| same, "not found" status | - | - | - | Treat `StatusCode == NotFound` as "no customer yet"; every other status is a failure, never "not found" | - | Confirmed against the sandbox (the map declares no 404 for this operation) |
| `client.Customers.CreateCustomer(request)` -> `Task<CustomerResponse>` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest`: `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?` | `CreateCustomerRequest.Customer (customer)` required: `MaxioAdvancedBilling.Models.CreateCustomer` with `FirstName (first_name): string` **required**, `LastName (last_name): string` **required**, `Email (email): string` **required**, `Reference (reference): string?` (set it; unique per site) | as above; keep `Customer.Id` | A: `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`; `TryGetCustomerErrorResponseModel(out MaxioAdvancedBilling.Models.CustomerErrorResponseModel?)` [422]; `TryGetRawError`. Payload `Errors (errors): MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse?` with `TryGetCustomerError(out MaxioAdvancedBilling.Models.CustomerError?)` (`.Customer: string?`), `TryGetListOfString(out IReadOnlyList<string>?)`, `TryGetUnknown(out JsonElement)` | none | `map/operations/Customers.md`; `Models/CreateCustomer.cs`; `Api/Customers.cs` remarks ("only create one customer for a given reference value") |
| `client.Customers.ListCustomerSubscriptions(request)` -> `Task<IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>>` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest`: `CustomerId: int` required | none | each `SubscriptionResponse.Subscription` (`subscription`, **nullable**) is `MaxioAdvancedBilling.Models.Subscription` (fields below) | B: `ApiException<RawError>` | none: the request record has no page members | `map/operations/Customers.md` |
| `client.Subscriptions.CreateSubscription(request)` -> `Task<MaxioAdvancedBilling.Models.SubscriptionResponse>` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest`: `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?` | `CreateSubscriptionRequest.Subscription (subscription)` required: `MaxioAdvancedBilling.Models.CreateSubscription`. No member is marked required. Set `ProductHandle (product_handle): string?`, `CustomerId (customer_id): int?`, `Reference (reference): string?`. Remarks name `product_id`/`product_handle` and `customer_id`/`customer_reference`/`customer_attributes` as the selectors. Deliberately unset: `ProductId`, price point members, `CustomerReference`, `CustomerAttributes`, `PaymentProfileId`, `PaymentProfileAttributes`, `CreditCardAttributes`, `BankAccountAttributes`, `NextBillingAt`. `PaymentCollectionMethod (payment_collection_method)` is set as the payment row below says | `SubscriptionResponse.Subscription` (nullable: a null on 2xx is an unknown outcome) | A: `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`; `TryGetErrorListResponseModel(out MaxioAdvancedBilling.Models.ErrorListResponseModel?)` [422], `.Errors (errors): IReadOnlyList<string>` required; `TryGetRawError` | none | `map/operations/Subscriptions.md`; `Models/CreateSubscription.cs`; `Api/Subscriptions.cs` remarks |
| payment on create | - | - | - | Confirmed against the sandbox: with `PaymentCollectionMethod` unset, create answers 422 "No payment method was on file for the $299.00 balance". The code sends `MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance` when the plan's `RequireCreditCard` is not true, and leaves it unset otherwise (422 "Payment profile: cannot be blank") | - | Confirmed against the sandbox; `Models/CreateSubscription.cs` |
| `client.Subscriptions.FindSubscription(request)` -> `Task<SubscriptionResponse>` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest`: `Reference: string?` (always set it) | none | `SubscriptionResponse.Subscription` | A: `ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`; `TryGetNoContent(out RawError?)` [404]; `TryGetRawError` | none | `map/operations/Subscriptions.md` |
| subscription `reference` uniqueness | - | - | - | The map states no uniqueness rule for subscription references. Generate a fresh reference per create attempt so a find can only match that attempt; after a find, check the returned `Customer.Id` and `Product.Handle` match | - | UNVERIFIED |

**`MaxioAdvancedBilling.Models.Subscription` fields read** (all nullable; source `Models/Subscription.cs`):

| Property (wire) | Type | Use |
| --- | --- | --- |
| `Id (id)` | `int?` | identifier returned to the caller |
| `State (state)` | `MaxioAdvancedBilling.Models.Enums.SubscriptionState?` | state |
| `ProductPriceInCents (product_price_in_cents)` | `long?` | price the subscription is on (may differ from the product's current price) |
| `Currency (currency)` | `string?` | currency |
| `NextAssessmentAt (next_assessment_at)` | `DateTimeOffset?` | next billing date (next charge or retry attempt) |
| `CurrentPeriodEndsAt (current_period_ends_at)` | `DateTimeOffset?` | end of current period; fallback for the above |
| `Product (product)` | `MaxioAdvancedBilling.Models.Product?` | plan `Name`, `Handle`, `Interval`, `IntervalUnit` |
| `Customer (customer)` | `MaxioAdvancedBilling.Models.Customer?` | ownership check after a find |
| `Reference (reference)` | `string?` | matching an attempt |
| `CancelAtEndOfPeriod (cancel_at_end_of_period)` | `bool?` | optional display |

**Enums** (open string enums, not C# enums; namespace `MaxioAdvancedBilling.Models.Enums`):

| Enum | Members (wire value) | Source |
| --- | --- | --- |
| `SubscriptionState` | Live per its docs: `Pending`(pending), `Assessing`(assessing), `Trialing`(trialing), `Active`(active), `Paused`(paused). Problem: `PastDue`(past_due), `SoftFailure`(soft_failure), `Unpaid`(unpaid). End of life per its docs: `Canceled`(canceled), `Expired`(expired), `FailedToCreate`(failed_to_create), `OnHold`(on_hold), `Suspended`(suspended), `TrialEnded`(trial_ended). Declared but not grouped: `AwaitingSignup`(awaiting_signup) | `Models/Enums/SubscriptionState.cs` |
| `IntervalUnit` | `Day`(day), `Month`(month) | `Models/Enums/IntervalUnit.cs` |
| `CollectionMethod` | `Automatic`, `Remittance`, `Prepaid`, `Invoice` (not sent by this plan) | `Models/Enums/CollectionMethod.cs` |

Which states count as "already subscribed" is an application decision. Decided (`MaxioBillingGateway.ToSubscription` sets `HasEnded`): every state except `Canceled`, `Expired`, `FailedToCreate`, `TrialEnded` blocks a new create for the same plan, including unrecognised and missing values.

**Client construction, auth, servers, exceptions**

| Fact | Value | Source |
| --- | --- | --- |
| DI registration | `services.AddMaxioAdvancedBillingClient(Action<MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions>? configure)` returns `IHttpClientBuilder`; singleton `MaxioAdvancedBilling.MaxioAdvancedBillingClient`; `configure` runs once, at first resolve; it receives no `IServiceProvider` | `ServiceCollectionExtensions.cs` |
| Constructor | `new MaxioAdvancedBillingClient(HttpClient httpClient, MaxioAdvancedBillingClientOptions options)` | `sdk-map.md` |
| Basic auth | `options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }` (both members required) | `sdk-map.md` |
| Environment | `options.Environment`: `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (default) or `.Eu` | `sdk-map.md` |
| Site | `options.Server.Production.Us.Site = <Maxio:Subdomain>` (default is the literal `subdomain`); template `https://{site}.chargify.com` | `Servers/ProductionOptions.cs` |
| Base URL override | `options.Server.Production.Us.BaseUrl = <Maxio:BaseUrl>` when set; used verbatim apart from a trimmed trailing `/`. Set it on the environment member actually selected | `Core/Models/UrlTemplate.cs` |
| Retry / timeout | `options.Retry` (`MaxioAdvancedBilling.Core.Configuration.RetryOptions { MaxRetries }`, default 3), `options.Timeout` (default 100 s); per call `new MaxioAdvancedBilling.Core.RequestOptions { MaxRetries = 0, Timeout = ... }` | `Core/Configuration/RetryOptions.cs`, `Core/RequestOptions.cs` |
| Exceptions | namespace `MaxioAdvancedBilling.Core.Exceptions`: `SdkException` base; `ApiException`, `ApiException<TError>` (`StatusCode`, `Headers`, `Error`), `ResponseDeserializationException`, `SdkConnectionException`, `SdkTimeoutException` (derives from the connection one), `AuthSchemeException`. A caller-cancelled token surfaces as `OperationCanceledException` | `Core/Exceptions/`, `Core/RetryPolicy.cs` |
| Usings | `MaxioAdvancedBilling`, `.Models`, `.Models.Enums`, `.Models.AnyOf`, `.Errors`, `.Requests.ProductFamilies`, `.Requests.Customers`, `.Requests.Subscriptions`, `.Servers`, `.Core`, `.Core.Configuration`, `.Core.Exceptions`, `.Core.ErrorResponse`, `.Core.Authentication.Basic` | `sdk-map.md` |

**CROSS-OPERATION INVARIANTS**

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The plan handle a caller sends must be one this application offers: a non-archived product of the configured `Maxio:ProductFamilyHandle` family. Customer ids and subscription references are never taken from the caller | `CreateSubscription` <- `ListProductsForProductFamily` | The subscribe service, before the claim write and before any Maxio write: it looks the handle up in the result of the same catalog member that serves `GET /api/subscription-plans`, and rejects an unknown handle as a client error |

## 3. Trap notes

| # | Step | Hazard | Pointer |
| --- | --- | --- | --- |
| T1 | 2 | Application fact: the SDK's central pins are `System.Text.Json` 10.0.16 and `System.Net.Http.Json`, `Microsoft.Extensions.Http`, `Microsoft.Extensions.Logging.Abstractions` 10.0.8, while this repo's `Directory.Packages.props` pins 8.0.x. Which project takes the reference decides whether restore fails with a package downgrade (NU1605) in another project (`FunctionalTests` and `Web` reference lower pins more directly). Raise the repo's central pins if it does | MUST load `maxio-advanced-billing:dotnet-getting-started` |
| T2 | 3 | When the registration callback runs and which configuration sources it can see at that moment: reading settings too early silently misses host and test overrides | MUST load `maxio-advanced-billing:dotnet-client-initialization` |
| T3 | 3 | A blank credential part, and what the SDK reads from its own environment variables when a credential is unset: the cost is a 401 or `AuthSchemeException` on the first real call | MUST load `maxio-advanced-billing:dotnet-authentication` |
| T4 | 3 | Base URL and site are set per environment member and per server group: the wrong one sends traffic to a placeholder or the wrong host | MUST load `maxio-advanced-billing:dotnet-configuration-resilience` |
| T5 | 3, 6 | What `Timeout` actually bounds, and which writes can still be re-sent by the SDK | MUST load `maxio-advanced-billing:dotnet-configuration-resilience` |
| T6 | 4, 6 | Request-record shapes and nullable `Body` members: flat-argument calls do not compile, a forgotten body sends nothing useful | MUST load `maxio-advanced-billing:dotnet-calling-endpoints` |
| T7 | 4, 7 | Open string enums and all-nullable response fields: serialising or comparing them naively returns wrong or empty values to our callers | MUST load `maxio-advanced-billing:dotnet-models` |
| T8 | 6, 7, 8 | Which exception types reach the catch, and typed versus raw bodies. Application fact: `ExceptionMiddleware` returns `exception.Message` with a 500 for anything but `DuplicateException`, so an untranslated SDK exception leaks provider details to callers | MUST load `maxio-advanced-billing:dotnet-error-handling` |
| T9 | 6 | A client that disconnects (the double-click case) cancels the request token: a write using that token may be abandoned after Maxio has already acted | MUST load `maxio-advanced-billing:dotnet-configuration-resilience` |
| T10 | 8 | Where to fake the transport and how to provoke error and connection-failure paths without reaching Maxio. Application fact: `FunctionalTests` runs in the `Testing` environment (no user-secrets) and both test projects boot the real `Program`, so startup validation will stop them unless they get placeholder `Maxio:` values | MUST load `maxio-advanced-billing:dotnet-testing` |

## 4. REQUIRED READING (load all before implementation starts)

| Skill | Step it governs |
| --- | --- |
| `maxio-advanced-billing:dotnet-getting-started` | 2: referencing the SDK, namespaces |
| `maxio-advanced-billing:dotnet-client-initialization` | 3: DI registration |
| `maxio-advanced-billing:dotnet-authentication` | 3: credentials and startup check |
| `maxio-advanced-billing:dotnet-configuration-resilience` | 3, 6: servers, retries, timeouts, paging, logging |
| `maxio-advanced-billing:dotnet-calling-endpoints` | 4, 6, 7: calls |
| `maxio-advanced-billing:dotnet-models` | 4, 6, 7: payloads and mapping |
| `maxio-advanced-billing:dotnet-error-handling` | 6, 7, 8: error boundary |
| `maxio-advanced-billing:dotnet-testing` | 8: tests |

Hazard row (verbatim): a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Bind the `Maxio:` section through `IConfiguration` into a settings class validated at host start (options validation with validate-on-start). Refuse to start when `ApiKey` or `ProductFamilyHandle` is blank; when both `Subdomain` and `BaseUrl` are blank; or when `BaseUrl` is set but is not an absolute http(s) URI. The password is the constant `x`. Credentials are always set in code, so the SDK's own `MAXIO_ADVANCED_BILLING_BASIC_AUTH_*` variables are not relied on. Test hosts supply obvious placeholders |
| 2 | Secret sourcing and rotation | Development: `dotnet user-secrets` for `src/PublicApi` (it already has a `UserSecretsId`), loaded from `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, `MAXIO_DEFAULT_PRODUCT_FAMILY` into `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`. User-secrets load only in the Development environment; elsewhere supply `Maxio__ApiKey` etc. or a configuration provider. The options are built once and held by the singleton, so a rotated key needs a restart; no hot rotation is required |
| 3 | Total timeout budget | `options.Timeout` = 10 s. Each endpoint operation also runs under a 30 s overall deadline (`CancellationTokenSource`), which is what the caller gets: at most about 30 s, plus one 10 s settlement re-read after a failed write. Reads link the deadline to the request-aborted token; writes use a deadline that is **not** linked to it |
| 4 | Retries | Reads: `options.Retry = new RetryOptions { MaxRetries = 2 }`. `CreateCustomer` and `CreateSubscription`: `new RequestOptions { MaxRetries = 0 }` on the call |
| 5 | Idempotency and ambiguous writes | Neither request record has a key member; the injected `Idempotency-Key` header is not one. `CreateCustomer`: Maxio allows one customer per `reference`; on 422 or unknown outcome re-read by reference. `CreateSubscription`: no key; reconcile with `FindSubscription` on the per-attempt reference stored in the claim before the call |
| 6 | Observability | Information: subscribe outcome with our `CorrelationId()`, plan handle, Maxio customer id and subscription id. Warning: provider 4xx with status and `ErrorListResponseModel.Errors`. Error: unknown outcome, 401/403, connection failure. The error body models carry no correlation id; also log the `X-Request-Id` response header from `ApiException.Headers` when present (UNVERIFIED that Maxio sends it). Never log request bodies, the key or email addresses |
| 7 | Sensitive data | In scope: customer name and email in the `CreateCustomer` JSON body; no card or bank data. Keep `LogRequestBody` off (default). The DI extension assigns the host's `ILoggerFactory` to `Logging.LoggerFactory`, so `MAXIO_ADVANCED_BILLING_LOG` cannot switch body logging on; do not override it with null. Form-body deny-list: N/A (JSON only). The SDK logger masks query values such as `reference` by default |
| 8 | Environment selection | Only the `Production` server group is used (`Ebb` is untouched). Default `ServerEnvironment.Us`, site from `Maxio:Subdomain`; `Maxio:BaseUrl`, when set, is used verbatim instead. The SDK has no sandbox environment: sandbox isolation comes from configuring a sandbox site and its key; automated tests use a stubbed `HttpClient` and placeholders. No environment key was added, to keep to the task's key list: `SubscriptionBillingServiceCollectionExtensions.Configure` selects `Us`; a site elsewhere sets `Maxio:BaseUrl` |
| 9 | Duplicate prevention under concurrency | See DUPLICATE CLAIMS |
| 10 | Partial results | The plans response carries a `truncated` flag (see PAGED READS) |
| 11 | Unknown outcomes | See UNKNOWN OUTCOMES. Treat as unknown: `SdkConnectionException` (including timeout), cancellation by our deadline, `ResponseDeserializationException` on a 2xx, a 5xx status, and a 2xx with a null `Subscription` |
| 12 | Missing local records | No read depends on a local record. `GET /api/my-subscriptions` looks the customer up by the reference derived from the token; not found -> 200 with an empty list (no customer is created by a GET). `POST` after a restart (in-memory claims gone) finds the existing customer by reference and the existing subscription by listing before creating |

**Identity facts and the decisions they force**

| Fact | Consequence / decision |
| --- | --- |
| With `UseOnlyInMemoryDatabase=true`, Identity user ids are regenerated on every restart, while Maxio records persist | The customer reference must come from the username (the token's name claim), not `ApplicationUser.Id`. Decided: `eshop:` + lower-cased username (`Subscriber.CustomerReference`) |
| `CreateCustomer` requires first name, last name and email; the token has only a username, and `ApplicationUser` has no name fields | Decided: email from `UserManager`, falling back to the username (`CurrentSubscriber.GetAsync`); first name is the local part of the email, last name `Shopper` (`MaxioBillingGateway.CreateCustomerAsync`) |
| The request body of `POST /api/subscriptions` is ours to define; the task calls the Pro plan the default, but handles differ per catalog | Decided: `planHandle` is required, no hard-coded default (`SubscribeRequest`, `CreateSubscriptionEndpoint.HandleAsync`) |
| Response status and shape for "created" versus "already subscribed" | Decided: 201 new, 200 existing, 400 unknown plan, 422 refused, 409 pending, 503 unavailable, 502 misconfigured (`CreateSubscriptionEndpoint`, `ExceptionMiddleware`). A duplicate request waits up to 10 s for the one in flight (`SubscriptionService.AcquireClaimAsync`) and then returns the same subscription |

**Subscribe order:** validate handle -> claim -> `ReadCustomerByReference` (-> `CreateCustomer` if not found) -> `ListCustomerSubscriptions` (same plan in a blocking state -> return it) -> store the new attempt reference on the claim -> `CreateSubscription` -> record result and release the claim.

**DUPLICATE CLAIMS**

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `SubscriptionClaims` table in `CatalogContext` (SQL Server in real deployments, in-memory on this machine). Key = the customer reference | Primary key on the claim key: the second insert fails before any Maxio write | `SubscriptionClaimStore.TryAddAsync` catches `DbUpdateException` / `ArgumentException` and returns false; `AcquireClaimAsync` waits for the holder, else 409 | `SubscriptionClaimStore.TryAddAsync` (from `SubscriptionService.AcquireClaimAsync`), then `MaxioBillingGateway.CreateCustomerAsync` |
| `CreateSubscription` | Same table and same per-user row (one in-flight subscribe per user; the row also holds the plan handle and attempt reference) | Same primary key | Same `catch` | `SubscriptionClaimStore.TryAddAsync` (from `SubscriptionService.AcquireClaimAsync`), then `MaxioBillingGateway.CreateSubscriptionAsync` |

Claim lifetime: release it on success and on a definite refusal (4xx); keep it, marked unknown, when the outcome is unknown. The provider read under the claim is what stops a later, non-concurrent duplicate, so a cancelled subscription never blocks re-subscribing. A process crash can leave a row behind: give it a timestamp and let a later request take it over only after the deadline has passed and after re-reading Maxio, with a takeover that two callers cannot both win.

**PAGED READS**

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` (`PerPage` = 200, `Page` 1..n until a short page) | A fixed maximum of 10 pages | A `truncated: true` property on the plans response (and on the catalog member's return type); subscribe must not report "unknown plan" as certain when the list was truncated | `MaxioBillingGateway.ListPlansAsync` sets `PlanCatalog.Truncated`; `SubscriptionPlanListEndpoint` returns it; `SubscriptionService.FindOfferedPlanAsync` honours it |

**UNKNOWN OUTCOMES**

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference` | The customer reference | `catch` in `SubscriptionService.CreateCustomerAsync`; if unresolved, `SubscribeAsync` marks the claim unknown and `CanTakeOverAsync` settles it | `SubscriptionEndpointsTest.FindsTheCustomerWhenTheCreateAnswerIsLost` |
| `CreateSubscription` | `FindSubscription` (then check `Customer.Id` and `Product.Handle`; `ListCustomerSubscriptions` as fallback, matching `Reference`) | The per-attempt subscription reference stored on the claim before the call | `catch` in `SubscriptionService.EnrollAsync` (`TryFindAttemptAsync`); if unresolved, `SubscribeAsync` marks the claim unknown, settled by `CanTakeOverAsync` or `SettleFromListingAsync` | `FindsTheSubscriptionWhenTheCreateAnswerIsLost`, `HoldsAnUnconfirmedCreateAsPendingUntilItExpires` |

A re-read that finds nothing right after a timeout does not prove the write did not happen: keep the claim as unknown, answer with a retryable "outcome pending" error, and have the next subscribe (and `GET /api/my-subscriptions`) re-read by the stored reference and settle the row.

## 6. Assumptions & Blockers

Blockers: none.

Assumptions:

- The `MAXIO_DEFAULT_PRODUCT_FAMILY` value is the family **handle**; it is passed as `handle:<value>`. The metered component needs no work for these three endpoints.
- A user may hold one non-ended subscription per plan; subscribing to a second, different plan is allowed. Plan changes and cancellation are not requested.
- Durability of claims: real deployments use the SQL Server `CatalogContext` (add a migration); with `UseOnlyInMemoryDatabase=true` claims live only for the process lifetime and cross-restart protection comes from the provider reads.
- The SDK reference is a machine-local `ProjectReference` into the plugin directory: builds on another machine, in CI or in the Docker image need it re-pointed. State this at handover.
- The seeded plans accept a subscription with no payment method, provided it is collected by remittance (confirmed against the sandbox; see the payment row in section 2).
- The application decisions this plan left open are recorded in the rows where they arose (sections 2 and 5).
