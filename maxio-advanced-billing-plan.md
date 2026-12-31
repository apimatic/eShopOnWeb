# Maxio Advanced Billing: subscription billing for eShopOnWeb (plan and contract sheet)

SDK source (plugin-relative): `sdk/dotnet/` in the `maxio-advanced-billing` plugin. All paths in the **source** column are relative to it. Root namespace `MaxioAdvancedBilling`.

## 1. Scope and sequence

In scope: `GET /api/subscription-plans`, `POST /api/subscriptions`, `GET /api/my-subscriptions` on `src/PublicApi`, JWT-authenticated. Out of scope: plan change, cancel, metered usage (`api-call`), webhooks, Web/Blazor UI.

| # | Step | Operations |
| --- | --- | --- |
| 1 | Reference the SDK project (`sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`) from the project holding the Maxio adapter; `global.json` rollForward `latestMajor` (the SDK is C# 14, so the .NET 10 compiler is needed) | none |
| 2 | Settings bound from `Maxio:` (`ApiKey`, `Subdomain`, `ProductFamilyHandle`, `BaseUrl`), startup validation, DI registration; load env vars into PublicApi user-secrets | none |
| 3 | Claim/record store in the codebase's own database | none |
| 4 | Plan catalogue read (also the legal set for subscribe) | `ListProductsForProductFamily` |
| 5 | Ensure customer (read by reference; claim; create; settle) | `ReadCustomerByReference`, `CreateCustomer` |
| 6 | Subscribe (validate plan; ensure customer; check existing; claim; create; settle) | `ListProductsForProductFamily`, `ListCustomerSubscriptions`, `CreateSubscription`, `FindSubscription` |
| 7 | My subscriptions (never creates anything) | `ReadCustomerByReference`, `ListCustomerSubscriptions` |
| 8 | One error boundary: Maxio failure to app exception to HTTP status, via `src/PublicApi/Middleware/ExceptionMiddleware.cs` | all |
| 9 | Tests with a stubbed `HttpClient`, then live sandbox verification of the three routes | all |

Repo conventions (pattern and the one exemplar to imitate):

| Convention | Exemplar |
| --- | --- |
| `MinimalApi.Endpoint` `IEndpoint<IResult, ...>` with `AddRoute`, `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]` | `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` |
| Request/response files `XEndpoint.XRequest.cs` / `.XResponse.cs`, deriving `BaseRequest` / `BaseResponse` (correlation id) | `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.CreateCatalogItemResponse.cs` |
| Identity in the token is only the `ClaimTypes.Name` claim (user name); no user-id claim | `src/Infrastructure/Identity/IdentityTokenClaimService.cs` |
| Persistence: `CatalogContext` + `IRepository<T>` (`T : class, IAggregateRoot`), EF configs under `Data/Config` | `src/Infrastructure/Data/EfRepository.cs` |
| Exception to HTTP status in middleware; `DuplicateException` to 409 | `src/PublicApi/Middleware/ExceptionMiddleware.cs` |
| Central package management | `Directory.Packages.props` |

Build hazard (from the SDK csproj and repo props, not the map): a `net8.0` consumer takes the SDK's `netstandard2.0` build, which brings 10.x `Microsoft.Extensions.*` / `System.Text.Json` packages. `ApplicationCore` references `System.Text.Json` 8.x directly, so do not put the SDK reference there. `Web` references `Infrastructure`, so restore and build the whole solution after adding it.

## 2. CONTRACT SHEET

**WARNING: signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.**

**WARNING: every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.**

Every operation below also takes `RequestOptions? requestOptions = null, CancellationToken cancellationToken = default` (`MaxioAdvancedBilling.Core.RequestOptions`: `LogLevel?`, `Headers`, `Hooks`, `Timeout: TimeSpan?`, `MaxRetries: int?`). All are on the `Production` server group, auth `BasicAuth`.

### Operations

| Controller and signature | Request record and members | Body model and fields | Response and fields read | Error case, accessors, payload | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies.ListProductsForProductFamily(request)` returns `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: `ProductFamilyId: string, required` (id, or handle prefixed `handle:`; pass `"handle:" + Maxio:ProductFamilyHandle`; the SDK percent-encodes the colon, which the sandbox accepts: verified), `Page: int = 1`, `PerPage: int = 20` (max 200), `IncludeArchived: bool?` (leave unset) | none | each item: `Product (product)`, required; see Product fields below | A: `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`: `TryGetString(out string)` [404], `TryGetRawError(out RawError)` [other] | no SDK pager; `page`/`per_page` driven by the caller | `map/operations/ProductFamilies.md`; `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs` |
| `client.Customers.ReadCustomerByReference(request)` returns `MaxioAdvancedBilling.Models.CustomerResponse` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`: `Reference: string, required` | none | `Customer (customer)`, required; inner `Id (id): int?`, `Reference (reference): string?` | B: `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; `ex.StatusCode` | none | `map/operations/Customers.md` |
| same, "not found" signal | | | | the status a miss returns is not declared. Only `HttpStatusCode.NotFound` means "no customer"; every other status, and any unreadable body, is a failure. **Verified on the sandbox:** a miss is 404 | | live sandbox |
| `client.Customers.CreateCustomer(request)` returns `CustomerResponse` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest`: `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?` (always set it) | `CreateCustomerRequest.Customer (customer): MaxioAdvancedBilling.Models.CreateCustomer, required`. Fields: `FirstName (first_name): string, required`, `LastName (last_name): string, required`, `Email (email): string, required`, `Reference (reference): string?` (always set; documented unique per customer) | `Customer.Id (id): int?` (null is a failure) | A: `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`: `TryGetCustomerErrorResponseModel(out MaxioAdvancedBilling.Models.CustomerErrorResponseModel)` [422], `TryGetRawError` [other]. Payload `Errors (errors): MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse?` with `TryGetCustomerError(out CustomerError)` (field `Customer (customer): string?`), `TryGetListOfString(out IReadOnlyList<string>)`, `TryGetUnknown(out JsonElement)` | none | `map/operations/Customers.md`; `Models/CreateCustomer.cs`; `Models/CustomerErrorResponseModel.cs` |
| `client.Customers.ListCustomerSubscriptions(request)` returns `IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest`: `CustomerId: int, required` | none | each item: `Subscription (subscription): MaxioAdvancedBilling.Models.Subscription?`; see Subscription fields below | B: `ApiException<RawError>` | none declared (request has no paging members) | `map/operations/Customers.md` |
| `client.Subscriptions.CreateSubscription(request)` returns `SubscriptionResponse` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest`: `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?` (always set it). No idempotency-key member | `CreateSubscriptionRequest.Subscription (subscription): MaxioAdvancedBilling.Models.CreateSubscription, required`. The model marks nothing required. Send: `ProductHandle (product_handle): string?` (the validated plan), `CustomerId (customer_id): int?` (from the customer this app resolved), `Reference (reference): string?` (app's own, for reconciliation). Doc-named and left out: `product_id`, `product_price_point_handle/id`, `custom_price`, `customer_reference`, `customer_attributes`, `payment_profile_id`, `payment_profile_attributes`, `credit_card_attributes`, `bank_account_attributes`, `components`, `coupon_codes`, `next_billing_at`, `offer_id` | `Subscription (subscription): Subscription?` (null on a success is an unknown outcome) | A: `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`: `TryGetErrorListResponseModel(out MaxioAdvancedBilling.Models.ErrorListResponseModel)` [422], `TryGetRawError` [other]. Payload `Errors (errors): IReadOnlyList<string>, required` | none | `map/operations/Subscriptions.md`; `Models/CreateSubscription.cs`; `Api/Subscriptions.cs` remarks |
| same, payment method | | `PaymentCollectionMethod (payment_collection_method): MaxioAdvancedBilling.Models.Enums.CollectionMethod?` | | **Verified on the sandbox:** left unset, both seeded plans answer 422 "No payment method was on file for the $X balance". `MaxioBillingGateway.CreateSubscriptionAsync` sends `CollectionMethod.Remittance`, which succeeds with state `active` | | live sandbox |
| `client.Subscriptions.FindSubscription(request)` returns `SubscriptionResponse` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest`: `Reference: string?` (always set it) | none | `Subscription (subscription): Subscription?` | A: `ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`: `TryGetNoContent(out RawError)` [404], `TryGetRawError` [other; false on a 404] | none | `map/operations/Subscriptions.md` |

### Response model fields

| Model (`MaxioAdvancedBilling.Models`) | Fields the integration reads (all nullable) | Source |
| --- | --- | --- |
| `Product` | `Id (id): int?`, `Handle (handle): string?`, `Name (name): string?`, `Description (description): string?`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): Enums.IntervalUnit?`, `ArchivedAt (archived_at): DateTimeOffset?`, `RequireCreditCard (require_credit_card): bool?`, `ProductFamily (product_family): ProductFamily?` (`Handle (handle): string?`) | `Models/Product.cs`, `Models/ProductFamily.cs` |
| `Subscription` | `Id (id): int?`, `State (state): Enums.SubscriptionState?`, `Reference (reference): string?`, `ProductPriceInCents (product_price_in_cents): long?` (recurring amount this subscription holds; may differ from the product's current price), `Currency (currency): string?`, `NextAssessmentAt (next_assessment_at): DateTimeOffset?` (next charge/retry; use for next billing date), `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?` (fallback), `ActivatedAt (activated_at)`, `CreatedAt (created_at): DateTimeOffset?`, `Product (product): Product?` (null is possible; `Handle`, `Name`, `Interval`, `IntervalUnit`) | `Models/Subscription.cs` |

A plan with a null `Handle` cannot be subscribed to; drop it from the list.

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| `planHandle` accepted by subscribe must be the handle of a non-archived product in the configured family, as this app lists it | `CreateSubscription` <- `ListProductsForProductFamily` | subscribe service, against the same plan-list method the GET route uses, before any customer or subscription write |
| `CustomerId` sent to subscribe / list is the one resolved from the token's user, never a caller value | `CreateSubscription`, `ListCustomerSubscriptions` <- `ReadCustomerByReference` / `CreateCustomer` | ensure-customer method; no route accepts a customer id or reference |
| "already subscribed" is judged on this customer's subscriptions whose `Product.Handle` equals the plan and whose state is not ended | `CreateSubscription` <- `ListCustomerSubscriptions` | `SubscriptionService.SubscribeCustomerAsync`, after the claim is taken and before the create |
| a subscription reference searched after a failed create is exactly the one sent | `FindSubscription` <- `CreateSubscription` | built once by `SubscriptionService.SubscriptionReference`, held in a local and reused by the settlement look-up |

### Enum values

| Type (`MaxioAdvancedBilling.Models.Enums`, open string enums, not C# enums) | Static members (wire) | Source |
| --- | --- | --- |
| `SubscriptionState` | documented live: `Active`, `Assessing`, `Pending`, `Trialing`, `Paused`. Problem: `PastDue` (`past_due`), `SoftFailure` (`soft_failure`), `Unpaid`. End of life: `Canceled`, `Expired`, `FailedToCreate` (`failed_to_create`), `OnHold` (`on_hold`), `Suspended`, `TrialEnded` (`trial_ended`). Also `AwaitingSignup` (`awaiting_signup`, ungrouped) | `Models/Enums/SubscriptionState.cs` |
| `IntervalUnit` | `Day` (`day`), `Month` (`month`) | `Models/Enums/IntervalUnit.cs` |
| `CollectionMethod` | `Automatic`, `Remittance`, `Prepaid`, `Invoice` | `Models/Enums/CollectionMethod.cs` |

Which states block a second subscription is an application rule, decided in `CustomerSubscription.IsEnded`: every state blocks except `Canceled`, `Expired`, `FailedToCreate`, `TrialEnded` (`OnHold`/`Suspended` are resumable, so they block; a null or unrecognised state blocks).

**Observed on the sandbox:** a subscription is listed as `pending` while its creation is still in progress, and is removed again if creation is refused. The list is therefore read only after the claim is held.

### Client construction, auth, servers

| Fact | Value | Source |
| --- | --- | --- |
| DI registration | `services.AddMaxioAdvancedBillingClient(Action<MaxioAdvancedBillingClientOptions>? configure)` (namespace `MaxioAdvancedBilling`), returns `IHttpClientBuilder`; registers `MaxioAdvancedBillingClient` as singleton; configure runs once, at first resolve; it receives no `IServiceProvider`, so capture bound settings; fills `Logging.LoggerFactory` from DI; sets `HttpClient.Timeout` infinite | `src/MaxioAdvancedBilling/ServiceCollectionExtensions.cs` |
| Manual construction (tests) | `new MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBillingClientOptions)` | `sdk-map.md` |
| Options | `Environment`, `Retry` (`MaxioAdvancedBilling.Core.Configuration.RetryOptions`), `Logging` (`LoggingOptions`, record), `Timeout` (per attempt, default 100 s), `Server`, `BasicAuth`, `TimeProvider`, `Hooks` | `MaxioAdvancedBillingClientOptions.cs` |
| Auth | `BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }` | `sdk-map.md` Servers & auth |
| Environment | `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (default) or `.Eu` | `Servers/ServerEnvironment.cs` |
| Subdomain | `options.Server.Production.Us.Site` (default is the literal `"subdomain"`) | `Servers/ProductionOptions.cs` |
| Base URL override | `options.Server.Production.Us.BaseUrl` (default `https://{site}.chargify.com`); the SDK still substitutes a literal `{site}` and trims a trailing `/`; otherwise used as given | `Servers/ProductionOptions.cs`, `Core/Models/UrlTemplate.cs` |
| Exceptions | `MaxioAdvancedBilling.Core.Exceptions`: `SdkException` > `ApiException` (`StatusCode`, `Headers`) > `ApiException<TError>`, `ResponseDeserializationException`; `SdkConnectionException` > `SdkTimeoutException`; `AuthSchemeException` | `Core/Exceptions/` |

## 3. Trap notes

| Step | Hazard | Skill |
| --- | --- | --- |
| 2 | Who owns the `HttpClient` and how long the built client lives decides whether settings changes and handlers take effect. | MUST load `maxio-advanced-billing:dotnet-client-initialization` |
| 2 | A credential left unset does not fail at construction, and SDK environment-variable fallbacks exist; a blank key surfaces only at the first call. | MUST load `maxio-advanced-billing:dotnet-authentication` |
| 2 | What `Timeout` actually bounds, and what bounds a whole call, differ from what the name suggests; setting the base URL on the wrong environment node is silently ignored. | MUST load `maxio-advanced-billing:dotnet-configuration-resilience` |
| 2 | Which HTTP methods and statuses the SDK resends on its own decides whether one click can write twice. | MUST load `maxio-advanced-billing:dotnet-configuration-resilience` |
| 4-7 | Controller, request-record shape, `requestOptions` and `cancellationToken` placement are easy to get wrong from habit. | MUST load `maxio-advanced-billing:dotnet-calling-endpoints` |
| 4-7 | Success envelopes are one level deep, almost every response field is nullable, and enums are not C# enums. | MUST load `maxio-advanced-billing:dotnet-models` |
| 4 | A paged read with no SDK pager can silently return a partial catalogue. | MUST load `maxio-advanced-billing:dotnet-configuration-resilience` |
| 5-6 | A write can fail after Maxio acted, and what reaches your `catch` differs between a dropped connection, a per-attempt timeout and your own budget token firing; the re-read must still be able to run afterwards. | MUST load `maxio-advanced-billing:dotnet-configuration-resilience` |
| 8 | Two error cases are in play (typed and raw), a typed `catch` for the wrong operation compiles and never matches, and the existing middleware writes `exception.Message` to the caller. | MUST load `maxio-advanced-billing:dotnet-error-handling` |
| 9 | Where to stub the SDK and how to observe what was sent. | MUST load `maxio-advanced-billing:dotnet-testing` |

## 4. REQUIRED READING (load all before implementation starts)

| Skill | Step it governs |
| --- | --- |
| `maxio-advanced-billing:dotnet-client-initialization` | 2 |
| `maxio-advanced-billing:dotnet-authentication` | 2 |
| `maxio-advanced-billing:dotnet-configuration-resilience` | 2, 4-7 |
| `maxio-advanced-billing:dotnet-calling-endpoints` | 4-7 |
| `maxio-advanced-billing:dotnet-models` | 4-7 |
| `maxio-advanced-billing:dotnet-error-handling` | 8 |
| `maxio-advanced-billing:dotnet-testing` | 9 |

Hazard row (verbatim): a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Bind `Maxio` section from `IConfiguration` (PublicApi user-secrets in Development, loaded from `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, `MAXIO_DEFAULT_PRODUCT_FAMILY`). Host refuses to start (options validation on start) when `Maxio:ApiKey` or `Maxio:ProductFamilyHandle` is blank, or when both `Maxio:BaseUrl` and `Maxio:Subdomain` are blank; a present `BaseUrl` must be an absolute URI. Password is the literal `x`. Set `BasicAuth` explicitly so the SDK's `MAXIO_ADVANCED_BILLING_BASIC_AUTH_*` fallback never applies. User-secrets load only when the environment is Development. `tests/PublicApiIntegrationTests` boots the host: supply obviously fake `Maxio:` values through test configuration so it still starts without secrets. |
| 2 | Secret sourcing and rotation | Secret comes from user-secrets (Development) or the host's configuration provider (e.g. `Maxio__ApiKey`). Options are built once at first client resolve and captured in the singleton: rotation requires a process restart. No in-place rotation required. |
| 3 | Total timeout budget | One budget of 30 s per inbound request for all Maxio calls in it: a CTS linked to `HttpContext.RequestAborted`, `CancelAfter(30 s)`, applied in the single service that fronts the SDK. `options.Timeout` = 10 s per attempt. Post-failure settlement uses its own fresh 10 s token, not the expired or aborted one. Caller-visible worst case about 40 s. |
| 4 | Retry decision | Client `Retry.MaxRetries = 2` (reads: all GETs). `CreateCustomer` and `CreateSubscription` pass `new RequestOptions { MaxRetries = 0 }`. |
| 5 | Idempotency and ambiguous writes | `CreateCustomer`: no key member on the request record; real key is body `customer.reference` (documented unique), value `eshop:{lower-cased stored UserName}`. `CreateSubscription`: no key member; `subscription.reference` is set for reconciliation, and the map does not say it is unique. Both: claim first, then call, then settle by re-read. The SDK's `Idempotency-Key` header is not a key. |
| 6 | Observability | Information: customer ready, subscription created or already held (plan handle, Maxio customer and subscription ids). Warning: Maxio 422 with its `errors` strings; unsettled outcomes; refused requests in `ExceptionMiddleware`. Error: every other Maxio failure with operation name and HTTP status, and each 5xx billing response with method, path, failure and ASP.NET trace id. The SDK logs request lines with query values masked. The typed error bodies carry no correlation id, so none is logged from Maxio. |
| 7 | Sensitive data | Scope carries name and email (customer body; the reference contains the user name). No card or bank data. `LogRequestBody` off (default), `LoggerFactory` supplied by DI registration; keep `System.Net.Http` logging at Warning; never log request bodies, emails or `ex.ToString()` to the caller. No form bodies in scope, so no deny-list additions. |
| 8 | Environment selection | Only the `Production` server group is used (`Ebb` untouched). `ServerEnvironment.Us` (no `Maxio:` key selects an environment). `Maxio:BaseUrl` set: assign verbatim to `options.Server.Production.Us.BaseUrl` (this is also how an EU or mock host is targeted). Unset: `options.Server.Production.Us.Site = Maxio:Subdomain`. There is no sandbox environment member: test traffic is kept off live data by pointing at a sandbox site's subdomain and key. |
| 9 | Duplicate prevention | See DUPLICATE CLAIMS. The claim lives in `CatalogContext` (durable with SQL Server, migration `SubscriptionClaims`; this machine runs in-memory, where it lasts one process and the provider reads are the backstop). |
| 10 | Partial results | See PAGED READS. |
| 11 | Unknown outcomes | See UNKNOWN OUTCOMES. |
| 12 | Missing local records | No local record is a source of truth. `GET /api/my-subscriptions`: `ReadCustomerByReference` with the derived reference; 404 means empty list (nothing is created); otherwise `ListCustomerSubscriptions`. Subscribe reads the customer by reference and its subscriptions every time, so a restart that loses claims changes nothing. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `SubscriptionClaim` (string primary key) in `CatalogContext`; key `customer:{SHA-256 of reference}` (no personal data in keys or database error messages) | primary-key refusal of the second insert (`ArgumentException` in-memory, `DbUpdateException` on SQL Server) | `catch` in `EfSubscriptionClaimStore.TryAcquireAsync`; the loser re-reads by reference and, if still absent, gets 409 | `EfSubscriptionClaimStore.TryAcquireAsync` (from `SubscriptionService.EnsureCustomerAsync`), then `MaxioBillingGateway.CreateCustomerAsync` |
| `CreateSubscription` | same table; key `subscription:{SHA-256 of customerReference}:{planHandle}` | primary-key refusal of the second insert | `catch` in `EfSubscriptionClaimStore.TryAcquireAsync`; the loser gets 409, or the existing subscription if the earlier claim is marked unknown and the provider shows it | `EfSubscriptionClaimStore.TryAcquireAsync` (from `SubscriptionService.SubscribeCustomerAsync`), then `MaxioBillingGateway.CreateSubscriptionAsync` |

Rules for both, as implemented in `SubscriptionService.CloseClaimAsync` and `EfSubscriptionClaimStore.TryAcquireAsync`: the claim is taken first, the provider is read under it, and it is released as soon as the write is confirmed or definitely refused. It is kept, marked unknown, only when the outcome is unknown. A claim older than the 2 minute lease can be taken over by exactly one caller (concurrency token on `OwnerToken`). No completed claims are kept. SQL Server gets the table from the `SubscriptionClaims` EF migration.

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` (`PerPage = 200`, stop on a short page) | 5 pages | `truncated: bool` on the plans response (`PlanCatalog.Truncated`); a requested plan not found while truncated fails as a server error | `MaxioBillingGateway.ListPlansAsync`, surfaced by `SubscriptionPlanListEndpoint.HandleAsync` |

`ListCustomerSubscriptions` declares no paging.

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference` | customer reference `eshop:{username}` | `catch` in `SubscriptionService.EnsureCustomerAsync` calling `SettleAsync` | `SubscriptionEndpointsTest.CustomerCreatedButConnectionLostIsFoundByReference` |
| `CreateSubscription` | `FindSubscription` (on 404, also `ListCustomerSubscriptions` for a live one on the plan) | subscription reference `eshop:{username}:{planHandle}:{n}` | `catch` in `SubscriptionService.SubscribeCustomerAsync` calling `SettleAsync` | `SubscriptionEndpointsTest.SubscriptionCreatedButConnectionLostIsFoundByReference`, `UnconfirmedSubscriptionIsNotSentAgainStraightAway` |

Also treat as unknown and settle the same way: a 5xx on either create, a `ResponseDeserializationException` with a 2xx status, a success with null `Subscription`/`Id`, and cancellation of the budget token during the write. A 422 on `CreateCustomer` may mean the reference already exists: re-read by reference before reporting failure.

HTTP mapping, as implemented in `ExceptionMiddleware.StatusFor`: unknown plan 404; missing `planHandle` 400 (`CreateSubscriptionEndpoint`); claim in progress 409; Maxio 422 as 422 with its `errors` strings; Maxio 401/403, family 404, unreadable body, 5xx, connection failure and unsettled outcome 502 (the unknown-outcome message says to check the subscriptions first); 429 503; timeout 504.

## 6. Assumptions and Blockers

No blockers. Assumptions (decided, the user is not available):

1. `POST /api/subscriptions` requires `planHandle` in the body. No default plan is applied: `eshop-pro` must not be hard-coded and the mandated `Maxio:` keys include no default-plan setting.
2. Idempotency scope is one live subscription per user per plan. Subscribing to the other plan creates a second subscription (plan change is out of scope). A repeat request for a plan already held returns the existing subscription with 200; a new one returns 201.
3. The user's stable identity is the stored Identity `UserName`, lower-cased (look it up from the token name; the token carries the name as typed at login). `ApplicationUser.Id` is not used: it is regenerated on each in-memory restart and would create duplicate customers. The `eshop:` prefix assumes one app deployment per Maxio site; customers/subscriptions left by earlier runs are reused.
4. eShopOnWeb has no first/last name. Send the email local part as `FirstName`, `eShopOnWeb` as `LastName`, and the user's email (falling back to the user name) as `Email`.
5. "Next billing date" is `next_assessment_at`, falling back to `current_period_ends_at`. "Price" is `product_price_in_cents` with `currency`.
6. `ServerEnvironment.Us`; other hosts are reached through `Maxio:BaseUrl`.
7. The SDK is referenced as a project inside the plugin directory, not a NuGet package: the build (and any Docker/CI build of the published clone) only works where the plugin is installed at that relative path. Say so at hand-over.
8. `my-subscriptions` returns all of the customer's subscriptions, including ended ones, with their state; it is not filtered by product family.
9. Confirmed on the sandbox: a miss on `ReadCustomerByReference` is 404; `CreateSubscription` needs `payment_collection_method = remittance` for card-less signup; list responses populate `product`; `FindSubscription` finds a subscription by the reference sent.
10. The adapter lives in its own project, `src/Infrastructure.Maxio`, referenced only by `PublicApi`, so `Web` does not take the SDK dependency.
