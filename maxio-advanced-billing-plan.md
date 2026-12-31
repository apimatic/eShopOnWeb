# Maxio Advanced Billing: subscription billing for eShopOnWeb (PublicApi)

SDK: `MaxioAdvancedBilling` (.NET), plugin-relative root `sdk/dotnet/`. Reference `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` as a ProjectReference (never copy it; the path is machine-local, say so at handover). All source cells below are relative to `sdk/dotnet/`; `src/MaxioAdvancedBilling/` is abbreviated `S/`.

## 1. Scope & sequence

| # | Step | Operations |
| --- | --- | --- |
| 1 | Build setup: let `global.json` roll forward; add the SDK ProjectReference to the project that hosts the gateway (Infrastructure or PublicApi). Do not add it to ApplicationCore: it references `System.Text.Json` 8.0.3 directly and the SDK's netstandard2.0 asset needs 10.x (downgrade error expected). Restore and check for NU1605. | none |
| 2 | Secrets: copy `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, `MAXIO_DEFAULT_PRODUCT_FAMILY` into PublicApi user-secrets as `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`. `dotnet user-secrets set` prints the value, so discard its output. No values in any repo file. | none |
| 3 | Settings class bound to `Maxio`, startup validation, SDK client registration. | none |
| 4 | Plan catalog read and `GET /api/subscription-plans` (JWT). | `ListProductsForProductFamily` |
| 5 | Claim store in `CatalogContext` (new entity, string primary key), plus an EF migration for SQL Server (`CatalogContextSeed` migrates when the provider is SQL Server; in-memory ignores migrations). | none |
| 6 | Subscribe service and `POST /api/subscriptions` (JWT): validate plan, claim, ensure customer, check existing subscriptions, create, record, reconcile. | `ListProductsForProductFamily`, `ReadCustomerByReference`, `CreateCustomer`, `ListCustomerSubscriptions`, `CreateSubscription`, `FindSubscription` |
| 7 | `GET /api/my-subscriptions` (JWT). Never creates a customer. | `ReadCustomerByReference`, `ListCustomerSubscriptions` |
| 8 | Error translation from SDK exceptions to HTTP responses; tests (stubbed HttpClient); live verification against the sandbox. | all |

Not in scope: the metered component `api-call`, cancel/upgrade, webhooks, the `Web` storefront UI.

Repo conventions (pattern, then the one exemplar to imitate):
- POST endpoint, `MinimalApi.Endpoint` `IEndpoint<...>`, `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]` (the scheme must be named: `AddIdentity` makes cookies the default authenticate scheme): `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs`
- GET list endpoint: `src/PublicApi/CatalogBrandEndpoints/CatalogBrandListEndpoint.cs`
- Request/response DTO base classes: `src/PublicApi/BaseResponse.cs`
- Error to HTTP mapping, `DuplicateException` gives 409: `src/PublicApi/Middleware/ExceptionMiddleware.cs` (today any other exception gives 500 and echoes its message)
- EF configuration: `src/Infrastructure/Data/Config/CatalogBrandConfiguration.cs`; context: `src/Infrastructure/Data/CatalogContext.cs`
- Caller identity: the token carries only `ClaimTypes.Name` (the username exactly as typed at authenticate) and roles: `src/Infrastructure/Identity/IdentityTokenClaimService.cs`
- Test host: `tests/PublicApiIntegrationTests/ProgramTest.cs` boots PublicApi, so startup validation needs placeholder `Maxio` values in that test project's `appsettings.test.json`.

## 2. CONTRACT SHEET

WARNING: signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
WARNING: every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

All signatures also take `MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default`. All are on server group `Production`, auth `options.BasicAuth`.

| Operation | Signature (controller.method) | Request record members | Body fields | Response and fields read | Errors | Paging | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| List plans | `client.ProductFamilies.ListProductsForProductFamily(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest)` | `ProductFamilyId: string, required` (id, or `"handle:" + Maxio:ProductFamilyHandle`); `Page: int = 1`; `PerPage: int = 20, max 200`; `IncludeArchived: bool?` (leave unset) | none | `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>`; `.Product` (required): `Id int?`, `Handle string?`, `Name string?`, `Description string?`, `PriceInCents long?`, `Interval int?`, `IntervalUnit IntervalUnit?`, `ArchivedAt DateTimeOffset?`, `RequireCreditCard bool?` | Case A `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`: `TryGetString(out string?)` [404], `TryGetRawError` | page/per_page, no SDK helper | `map/operations/ProductFamilies.md`; `S/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `S/Models/Product.cs` |
| Find customer | `client.Customers.ReadCustomerByReference(MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest)` | `Reference: string, required` | none | `MaxioAdvancedBilling.Models.CustomerResponse`; `.Customer` (required): `Id int?`, `Reference string?`, `Email string?` | Case B `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; `ex.Error.StatusCode` | none | `map/operations/Customers.md` |
| (not-found status of the row above) | treat 404 as "no customer"; every other status is a failure, never "not found" | | | | | | Verified against the sandbox |
| Create customer | `client.Customers.CreateCustomer(MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest)` | `Body: CreateCustomerRequest?` (always set) | `MaxioAdvancedBilling.Models.CreateCustomerRequest { Customer (customer): CreateCustomer, required }`; `CreateCustomer`: `FirstName (first_name): string, required`, `LastName (last_name): string, required`, `Email (email): string, required`, `Reference (reference): string?` (always set; unique per site per the method remarks) | `CustomerResponse`; `.Customer.Id` | Case A `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`: `TryGetCustomerErrorResponseModel(out MaxioAdvancedBilling.Models.CustomerErrorResponseModel?)` [422], `TryGetRawError`. `.Errors` is `MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse?`: `TryGetCustomerError(out CustomerError?)` (`.Customer string?`), `TryGetListOfString(out IReadOnlyList<string>?)`, `TryGetUnknown(out JsonElement)` | none | `map/operations/Customers.md`; `S/Models/CreateCustomer.cs`; `S/Api/Customers.cs` remarks |
| List the customer's subscriptions | `client.Customers.ListCustomerSubscriptions(MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest)` | `CustomerId: int, required` | none | `IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>`; fields as in the row below | Case B `ApiException<RawError>` | none (no page members) | `map/operations/Customers.md` |
| Create subscription | `client.Subscriptions.CreateSubscription(MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest)` | `Body: CreateSubscriptionRequest?` (always set) | `MaxioAdvancedBilling.Models.CreateSubscriptionRequest { Subscription (subscription): CreateSubscription, required }`; set on `CreateSubscription`: `ProductHandle (product_handle): string?`, `CustomerId (customer_id): int?`, `Reference (reference): string?`, `PaymentCollectionMethod (payment_collection_method): MaxioAdvancedBilling.Models.Enums.CollectionMethod?` = `CollectionMethod.Remittance` (see section 6). Deliberately not set: `product_id`, price point members, `customer_reference`, `customer_attributes`, payment profile members, `next_billing_at`, coupons, components | `MaxioAdvancedBilling.Models.SubscriptionResponse`; `.Subscription` is **nullable** (`MaxioAdvancedBilling.Models.Subscription?`): `Id int?`, `State SubscriptionState?`, `Reference string?`, `ProductPriceInCents long?`, `Currency string?`, `NextAssessmentAt DateTimeOffset?`, `CurrentPeriodEndsAt DateTimeOffset?`, `CreatedAt DateTimeOffset?`, `Product Product?` (`Handle`, `Name`, `PriceInCents`, `Interval`, `IntervalUnit`) | Case A `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`: `TryGetErrorListResponseModel(out MaxioAdvancedBilling.Models.ErrorListResponseModel?)` [422] (`.Errors IReadOnlyList<string>`, required), `TryGetRawError` | none | `map/operations/Subscriptions.md`; `S/Models/CreateSubscription.cs`; `S/Models/Subscription.cs` |
| Find subscription (reconcile) | `client.Subscriptions.FindSubscription(MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest)` | `Reference: string?` (always set) | none | `SubscriptionResponse` (as above) | Case A `ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`: `TryGetNoContent(out RawError?)` [404], `TryGetRawError` | none | `map/operations/Subscriptions.md`; `S/Errors/FindSubscriptionError.cs` |

Every `ApiException<T>` derives from `MaxioAdvancedBilling.Core.Exceptions.ApiException`, which carries `StatusCode` (`System.Net.HttpStatusCode`), `Headers`, `ContentType` (`S/Core/Exceptions/ApiException.cs`).

Facts only live traffic can settle, with the defensive directive:

| Fact | Directive | Source |
| --- | --- | --- |
| Whether a signup with no payment method is accepted with `Remittance` | On 422, return the provider's `errors` strings to the caller as the reason; release the claim; do not retry with another method | Verified against the sandbox: accepted |
| Whether subscription `reference` is unique per site | Generate a fresh GUID per create attempt, so reconciliation never depends on uniqueness | UNVERIFIED |
| Which of `NextAssessmentAt` / `CurrentPeriodEndsAt` is populated | Next billing date = `NextAssessmentAt ?? CurrentPeriodEndsAt`; keep it nullable in the DTO | UNVERIFIED |
| Nullable fields may be absent | Skip products with no `Handle`; do not substitute 0 for a missing price | `S/Models/Product.cs` |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| `planHandle` accepted by `POST /api/subscriptions` must be the handle of a non-archived product returned for the configured family | `CreateSubscription` (`product_handle`) and `ListProductsForProductFamily` | `SubscriptionService.SubscribeAsync`, before the claim and before `CreateSubscription`: matched case-insensitively against the same catalog read that `GET /api/subscription-plans` uses, sending the handle as the list returned it. No match: 404, nothing written |

The caller supplies no other provider identifier: customer reference comes from the token, customer id from `ReadCustomerByReference`/`CreateCustomer`.

### Enum values needed

Enums are `OpenStringEnum` classes in `MaxioAdvancedBilling.Models.Enums`, not C# enums; `.Value` is the wire string.

| Enum | Members (wire) | Source |
| --- | --- | --- |
| `SubscriptionState` | `Pending, FailedToCreate, Trialing, Assessing, Active, SoftFailure, PastDue, Suspended, Canceled, Expired, Paused, Unpaid, TrialEnded, OnHold, AwaitingSignup` (snake_case of the name) | `S/Models/Enums/SubscriptionState.cs` |
| `IntervalUnit` | `Day` (`day`), `Month` (`month`) | `S/Models/Enums/IntervalUnit.cs` |
| `CollectionMethod` | `Automatic, Remittance, Prepaid, Invoice` | `S/Models/Enums/CollectionMethod.cs` |

"Existing subscription" for duplicate purposes = same product handle and state not in `Canceled, Expired, FailedToCreate, TrialEnded` (a null state counts as existing). Decided: implemented as `CustomerSubscription.IsLive` and `IsForPlan`, applied by `SubscriptionService.FindLiveAsync`.

### Client construction, auth, servers

| Fact | Value | Source |
| --- | --- | --- |
| DI | `services.AddMaxioAdvancedBillingClient(Action<MaxioAdvancedBillingClientOptions>)` (namespace `MaxioAdvancedBilling`) returns `IHttpClientBuilder`; registers `MaxioAdvancedBillingClient` as a singleton; the delegate runs at first resolve; assigns the container's `ILoggerFactory` when none is set | `S/ServiceCollectionExtensions.cs` |
| Constructor | `MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBillingClientOptions)` (the seam for tests) | `sdk-map.md` |
| Auth | `options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }` | `sdk-map.md` |
| Environment | `options.Environment = MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (default; `Eu` exists) | `sdk-map.md` |
| Site | `options.Server.Production.Us.Site = <Maxio:Subdomain>` (template `https://{site}.chargify.com`; the unset default is the literal `subdomain`) | `S/Servers/ProductionOptions.cs` |
| Base URL override | when `Maxio:BaseUrl` is non-blank: `options.Server.Production.Us.BaseUrl = <Maxio:BaseUrl>` (only a trailing `/` is trimmed; a `{site}` token would be substituted) | `S/Core/Models/UrlTemplate.cs` |
| Timeout / retry | `options.Timeout` (default 100 s); `options.Retry` is `MaxioAdvancedBilling.Core.Configuration.RetryOptions` (`MaxRetries` 3, `Delay` 1 s); per call `new RequestOptions { MaxRetries, Timeout }` | `sdk-map.md`; `S/Core/RequestOptions.cs` |

## 3. Trap notes

| Step | Hazard | Pointer |
| --- | --- | --- |
| 3 | Where the SDK's `HttpClient` comes from, its lifetime, and when the options delegate reads configuration (test hosts add configuration late) | MUST load `maxio-advanced-billing:dotnet-client-initialization` |
| 3 | A blank credential part is not a missing one; it surfaces only on the first call | MUST load `maxio-advanced-billing:dotnet-authentication` |
| 3, 6 | What `Timeout` actually bounds, and what bounds a whole call | MUST load `maxio-advanced-billing:dotnet-configuration-resilience` |
| 6 | Which of the two creates can be resent by the SDK on its own, and on which outcomes | MUST load `maxio-advanced-billing:dotnet-configuration-resilience` |
| 4 | Where the plan loop stops and what a short page means | MUST load `maxio-advanced-billing:dotnet-configuration-resilience` |
| 4, 6, 7 | The request-record and response-envelope shapes; reading one level too high compiles in some places and is empty | MUST load `maxio-advanced-billing:dotnet-calling-endpoints` |
| 4, 6, 7 | `State`, `IntervalUnit` are not C# enums; the 422 customer error body is a union; `required` members throw on read and on construction | MUST load `maxio-advanced-billing:dotnet-models` |
| 6, 8 | Case A and Case B are mixed across these six operations; a body that does not match its declared type is not caught by a typed catch; a provider 401 must not reach the caller as their own 401 | MUST load `maxio-advanced-billing:dotnet-error-handling` |
| 6 | What the inbound request's cancellation does to a create already sent | MUST load `maxio-advanced-billing:dotnet-error-handling` |
| 8 | Where to stub, and how to make a connection fail after the request is sent | MUST load `maxio-advanced-billing:dotnet-testing` |

## 4. REQUIRED READING (load all before implementing)

| Skill | Step |
| --- | --- |
| `maxio-advanced-billing:dotnet-client-initialization` | 3 |
| `maxio-advanced-billing:dotnet-authentication` | 3 |
| `maxio-advanced-billing:dotnet-configuration-resilience` | 3, 4, 6 |
| `maxio-advanced-billing:dotnet-calling-endpoints` | 4, 6, 7 |
| `maxio-advanced-billing:dotnet-models` | 4, 6, 7 |
| `maxio-advanced-billing:dotnet-error-handling` | 6, 7, 8 |
| `maxio-advanced-billing:dotnet-testing` | 8 |

Hazard (verbatim): a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

Other exception types (all under `MaxioAdvancedBilling.Core.Exceptions`, base `SdkException`): `SdkConnectionException`, its subclass `SdkTimeoutException`, `AuthSchemeException` (`S/Core/Exceptions/`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Bind section `Maxio` (`ApiKey`, `Subdomain`, `ProductFamilyHandle`, `BaseUrl`) from `IConfiguration`; validate on start: `ApiKey` and `ProductFamilyHandle` non-blank; `Subdomain` non-blank unless `BaseUrl` is set; `BaseUrl`, if set, an absolute http(s) URI. Host refuses to start otherwise. `BasicAuth` is always set in code, so the SDK's own `MAXIO_ADVANCED_BILLING_BASIC_AUTH_*` variables are not used. Password is the documented constant `x` |
| 2 | Secret sourcing and rotation | Env vars, copied into PublicApi user-secrets (loaded in Development; other environments use `Maxio__*` variables or a vault). Options are built once at first client resolve, so a rotated key needs a restart. No hot rotation |
| 3 | Total timeout budget | Per attempt `options.Timeout` = 10 s. Each read operation has a 20 s budget, retries included (`MaxioBillingGateway.ReadAsync`), so `GET /api/subscription-plans` is bounded at 20 s and `my-subscriptions` at 40 s. Each create is sent once with a 20 s timeout. `POST` has no overall budget: it is the sum of its calls, about 140 s in the worst case. Creates and reconciliation do not use the request-abort token |
| 4 | Retries | Reads: `Retry.MaxRetries = 2`, `Delay` 500 ms. `CreateCustomer` and `CreateSubscription`: `new RequestOptions { MaxRetries = 0, Timeout = 20 s }` |
| 5 | Idempotency and ambiguous writes | Neither create has an idempotency member on its request record; the SDK's `Idempotency-Key` header is not one. `CreateCustomer`: provider-unique `reference`, reconciled by `ReadCustomerByReference`. `CreateSubscription`: GUID in `reference`, stored in the claim before the call, reconciled by `FindSubscription` |
| 6 | Observability | Information: operation, status, elapsed (the SDK logs method, masked URL, status). Warning: provider 4xx with `errors` strings. Error: unknown outcome, 401/403, 5xx. The provider's error models declare no correlation id, so log `HttpContext.TraceIdentifier` and the claim's reference GUID, and return the trace id in the error body. Never return provider exception messages to callers |
| 7 | Sensitive data | No card data. Customer email and name are sent in the `CreateCustomer` JSON body: keep `LogRequestBody` false (default) and `LoggerFactory` explicit (the DI extension assigns it). The username is also the `reference` query value: the SDK masks it in its logs and strips the query from exception `RequestUri` (`S/Core/Logging/HttpLogger.cs`, `S/Core/Models/CallContext.cs`); our own logs do not print the username or email. No form bodies, so no deny-list additions |
| 8 | Environment selection | Only server group `Production` is used (`Ebb` untouched). `ServerEnvironment.Us` with `{site}` from `Maxio:Subdomain`; `Maxio:BaseUrl` replaces the base address verbatim (also the route for an EU-hosted site). The SDK has no sandbox environment: test traffic is kept off live data by using a sandbox site and its key. Automated tests use a stubbed `HttpClient` |
| 9 | Duplicate prevention under concurrency | DUPLICATE CLAIMS below; claims live in `CatalogContext` (durable on SQL Server; in-memory on this machine, where the provider-side read in step 6 covers restarts) |
| 10 | Partial results | Plan catalog: `PerPage = 200`, at most 10 pages; response carries `truncated: bool` |
| 11 | Unknown outcomes | UNKNOWN OUTCOMES below. Unknown means: `SdkConnectionException`/`SdkTimeoutException`, `ResponseDeserializationException` on the create, 5xx, or a 2xx with null `Subscription`. 4xx means refused: release the claim |
| 12 | Missing local records | `my-subscriptions` needs no local record: `ReadCustomerByReference`, 404 gives an empty list, else `ListCustomerSubscriptions`. Subscribe with no claim (restart): the `ListCustomerSubscriptions` check finds the existing subscription and returns it, recording it |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `CatalogContext` claim row, primary key `customer:{SHA-256 of reference}` | Primary-key violation on insert | `EfBillingClaimStore.TryAcquireAsync`: catches `DbUpdateException` and, for the in-memory provider, `ArgumentException` (pinned by `ClaimDuplicates.OnlyOneOfManyConcurrentCallersGetsAClaim`); caller gets 409 "in progress" | `SubscriptionService.EnsureCustomerAsync`: `_claims.TryAcquireAsync`, then `_gateway.CreateCustomerAsync` (`MaxioBillingGateway.CreateCustomerAsync`) |
| `CreateSubscription` | `CatalogContext` claim row, primary key `subscription:{SHA-256 of reference}:{planHandle lower-case}` | Primary-key violation on insert | Same catch; then `SubscriptionService.SettleHeldClaimAsync` reads the held claim: completed gives the existing subscription (200), pending gives reconciliation or 409 | `SubscriptionService.SubscribeAsync`: `_claims.TryAcquireAsync`, then `_gateway.CreateSubscriptionAsync` (`MaxioBillingGateway.CreateSubscriptionAsync`) |

Flow rules (claim, then SDK call, then record):
- Customer claim is held only around "read by reference, create if 404" and released once the outcome is known. A 422 from create: re-read by reference and use the customer if found, else surface the 422.
- Subscription claim: inserted with the new reference GUID and state Pending, before the `ListCustomerSubscriptions` check and the create; set to Completed with the subscription id afterwards; released on a provider refusal or any failure before the create was sent. A Completed claim whose subscription is gone or ended (per the live list) is released and re-acquired.
- Use a fresh `DbContext` scope per claim operation so a failed insert does not poison later saves.

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` | 10 pages of 200 | `truncated: true` on the catalog result and the `GET /api/subscription-plans` response | `MaxioBillingGateway.GetPlansAsync` sets `PlanCatalog.Truncated`; `SubscriptionPlanListEndpoint.HandleAsync` copies it to the response |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference` | customer reference (normalised username) | `SubscriptionService.EnsureCustomerAsync`, `catch (Exception ex) when (!IsKnownNotWritten(ex))`: re-reads; if not found the claim stays pending | `SubscriptionEndpointsTest.SettlesACustomerCreatedBeforeTheConnectionDropped`, `HoldsBackARetryWhileACustomerOutcomeIsUnknown` |
| `CreateSubscription` | `FindSubscription` | the GUID stored in the claim | `SubscriptionService.SubscribeAsync`, `catch (Exception ex) when (createSent && !IsKnownNotWritten(ex))`; a claim left pending is settled by `SettleHeldClaimAsync` | `SubscriptionEndpointsTest.SettlesASubscriptionCreatedBeforeTheConnectionDropped`, `HoldsBackARetryWhileASubscriptionOutcomeIsUnknown` |

Settling rule for `CreateSubscription`: in the catch, call `FindSubscription`; found: complete the claim and return success; 404 or the re-read fails: keep the claim Pending and answer 503 "outcome unknown, check my-subscriptions". The next `POST` for that user and plan settles it (live list and `FindSubscription`); a Pending claim older than 3 minutes with nothing found is released and retried.

## 6. Assumptions & Blockers

**Blockers: none.**

Assumptions (no one can be asked; decided here):
1. Signup without a card: `payment_collection_method = remittance`. The `next_billing_at` member docs say an immediate charge that cannot be collected from a card means the subscription is not created, so leaving the method at its default risks refusal for a paid plan with no payment method. Acceptance was verified against the sandbox; a site on the legacy Statements architecture names this value `invoice` instead (member docs).
2. `POST /api/subscriptions` requires `planHandle` in the body. No default plan is configured, because handles must not be hard-coded and the four `Maxio:` keys include none.
3. Customer reference = the token's username, lower-cased (stable across in-memory restarts, unlike Identity user ids). Email = the Identity user's `Email`, else the username; `first_name` = local part of the email; `last_name` = `eShopOnWeb` (the app holds no names). Decided: implemented in `Subscriber.FromAccount`, fed by `SubscriberResolver.ResolveAsync`.
4. One live subscription per user per plan; repeating the request returns the existing one (200) instead of creating another. Subscribing to a different plan is allowed. Decided: implemented in `SubscriptionService.SubscribeAsync`.
5. `MAXIO_ENVIRONMENT` is not bound: the task fixes the `Maxio:` keys. The SDK environment is `Us`; another host is reached through `Maxio:BaseUrl`.
6. `my-subscriptions` returns all of the customer's subscriptions, any state, any family. Decided: implemented in `SubscriptionService.GetSubscriptionsAsync`, newest first (`MySubscriptionListEndpoint.HandleAsync`).
7. Plan prices are returned in cents with interval; the product model carries no currency, so only subscriptions report `currency`.
8. On this machine claims are in the in-memory database and are lost on restart; the provider-side checks cover duplicates then. Across multiple instances the claim is only as strong as the shared database.
9. Decided: shapes are the DTOs in `PublicApi/SubscriptionEndpoints/`; the gateway and the only SDK reference are in `PublicApi/Billing/`, the rules in `ApplicationCore` (`SubscriptionService`), the claims in `Infrastructure` (`EfBillingClaimStore`). Status codes (`ExceptionMiddleware.HandleBillingExceptionAsync`): 201 created, 200 already subscribed, 400 bad request, 404 unknown plan, 422 refused, 409 in progress, 503 unknown or unavailable, 502 credentials or catalog settings wrong.
