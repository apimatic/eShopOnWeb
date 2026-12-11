# Maxio Advanced Billing plan: eShopOnWeb recurring subscriptions (Subscribe flow)

SDK source root (plugin-relative): `sdk/dotnet/` . Every `src/...` path below is relative to it.

## 1. Scope & sequence

Repo conventions (read-only survey; imitate the one exemplar):

| Convention | Exemplar |
| --- | --- |
| MinimalApi.Endpoint endpoint: class `IEndpoint<IResult, TRequest, TDeps>`, `AddRoute` with `app.MapPost("api/...", [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] ...)`, `.Produces<T>().WithTags(...)`, request/response classes in sibling files `X.Request.cs` / `X.Response.cs` | `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` |
| Error mapping: `ExceptionMiddleware` maps `DuplicateException` to 409 and everything else to 500 | `src/PublicApi/Middleware/ExceptionMiddleware.cs` |
| EF store: DbContexts registered in `Dependencies.ConfigureServices`, in-memory when `UseOnlyInMemoryDatabase=true`; entity config via `IEntityTypeConfiguration` under `Infrastructure/Data/Config` | `src/Infrastructure/Dependencies.cs`, `src/Infrastructure/Data/CatalogContext.cs` |
| Endpoint registration: `builder.Services.AddEndpoints()` + `app.MapEndpoints()` in `Program.cs` (new endpoints are discovered automatically) | `src/PublicApi/Program.cs` |
| JWT: token carries only `ClaimTypes.Name` (the Identity user name) and role claims; NO NameIdentifier / email / first or last name claim (read in `src/Infrastructure/Identity/IdentityTokenClaimService.cs`) | same |
| Tests: PublicApi integration tests with `appsettings.test.json` (`UseOnlyInMemoryDatabase: true`) | `tests/PublicApiIntegrationTests/` |

Steps (all Maxio calls via `MaxioAdvancedBilling` .NET SDK, handles only, no numeric ids hard-coded):

| # | Step | Operations |
| --- | --- | --- |
| 1 | Bind and validate `Maxio:` settings (ApiKey, Subdomain, ProductFamilyHandle, BaseUrl optional); fail fast at startup; register one singleton client | none |
| 2 | `GET /api/subscription-plans`: list the family's plans | `client.ProductFamilies.ListProductsForProductFamily` (path id = `handle:` + ProductFamilyHandle) |
| 3 | `POST /api/subscriptions` {planHandle}: identity from JWT `Name` claim, resolve app user (UserManager) for stable user id + email; validate planHandle is in the plan listing (step 2 call, fresh); write the claim row; ensure Maxio customer; create subscription; record ids; return plan/price/state/next billing date | `ListProductsForProductFamily`, `Customers.ReadCustomerByReference`, `Customers.CreateCustomer`, `Subscriptions.CreateSubscription`, (reconcile) `Subscriptions.FindSubscription` |
| 4 | `GET /api/my-subscriptions`: read caller's mapped rows from the app store, then read live state per row from Maxio | `Subscriptions.ReadSubscription` |
| 5 | EF store `UserSubscription` (new `SubscriptionContext` or entity on a new DbContext in Infrastructure; the existing `CatalogContext` is acceptable too, YOUR CALL) | none |
| 6 | Tests (unit with stubbed `HttpClient`, plus PublicApi integration tests) | all above |

Capability check: every operation needed exists in the map. Metered component `api-call` is seeded but no usage/allocation operation is in the hero flow; not used. No Blocker for missing capability (see §6 for the payment-method issue).

## 2. CONTRACT SHEET

> Signatures are generated code, verbatim: each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
>
> Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

All operations: `requestOptions` (`MaxioAdvancedBilling.Core.Configuration.RequestOptions?`) and `CancellationToken` follow the request. Auth `options.BasicAuth`, server group `Production`, no pagination object (lists return `IReadOnlyList<T>`), throw-only. Source for every row: map page named in the Source column.

| Controller | Signature | Request record (members) | Body model (wire names) | Response + fields read | Error case / accessors | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies` | `Task<IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>> ListProductsForProductFamily(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest request, ...)` | `ProductFamilyId: string, required` (value `handle:{handle}`); optional `Page: int = 1` (min 1), `PerPage: int = 20` (max 200), `IncludeArchived: bool?`, `Filter`, `Include`, date filters. Left out: date/filter/include members (not needed) | none | `ProductResponse.Product` (required) : `Id: int?`, `Name (name)`, `Handle (handle)`, `Description (description)`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): MaxioAdvancedBilling.Models.Enums.IntervalUnit?`, `TrialInterval`, `InitialChargeInCents`, `ArchivedAt`, `RequestCreditCard`, `RequireCreditCard` | Case A `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`: `TryGetString(out string?)` [404] ; `TryGetRawError` fallback | none object; page-based: default page size 20, so walk `Page` until a page returns fewer than `PerPage` (rule: empty page past the end) | `map/operations/ProductFamilies.md`; `Models/ProductResponse.cs`, `Models/Product.cs`; handle prefix rule `product-families.md` listProductsForProductFamily.1; absence of archived plans by default (`include_archived` not set) |
| `client.Customers` | `Task<MaxioAdvancedBilling.Models.CustomerResponse> ReadCustomerByReference(MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest request, ...)` | `Reference: string, required` | none | `CustomerResponse.Customer` (required) : `Id (id): int?`, `Reference (reference): string?`, `Email`, `FirstName`, `LastName` | Case B `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; not-found surfaces as `RawError.StatusCode` (404 assumed, `UNVERIFIED`: map does not state the status) | none | `map/operations/Customers.md`; `Models/CustomerResponse.cs`, `Models/Customer.cs` |
| `client.Customers` | `Task<CustomerResponse> CreateCustomer(MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest request, ...)` | `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?` (nothing marked required on the record) | `CreateCustomerRequest`: `Customer (customer): CreateCustomer, required`. `CreateCustomer`: `FirstName (first_name): string, required`, `LastName (last_name): string, required`, `Email (email): string, required`, `Reference (reference): string?` (carry it: it is the lookup key, rule createCustomer.1). Left out: address/vat/entity-identifier/org/locale/surcharging fields | `CustomerResponse` as above; read `Customer.Id` | Case A `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`: `TryGetCustomerErrorResponse1(out MaxioAdvancedBilling.Models.CustomerErrorResponse1?)` [422]; `TryGetRawError` | none | `map/operations/Customers.md`; `Requests/Customers/CreateCustomerOperationRequest.cs`; `Models/CreateCustomerRequest.cs`, `Models/CreateCustomer.cs`; rules `customers.md` createCustomer.1, .2 |
| `client.Subscriptions` | `Task<MaxioAdvancedBilling.Models.SubscriptionResponse> CreateSubscription(MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest request, ...)` | `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?` | `CreateSubscriptionRequest`: `Subscription (subscription): CreateSubscription, required`. `CreateSubscription` (all optional): `ProductHandle (product_handle): string?` (the plan handle), `CustomerId (customer_id): int?` or `CustomerReference (customer_reference): string?`, `Reference (reference): string?` (set it: reconciliation key), `PaymentCollectionMethod (payment_collection_method): MaxioAdvancedBilling.Models.Enums.CollectionMethod?`. Rule-tied, see §6: product + customer identifier required by the endpoint (createSubscription.8, .21); payment method required for a paid product (createSubscription.19). Left out: coupons, components, custom_price, trial/billing dates, payment profile attributes | `SubscriptionResponse.Subscription` (optional!) : `Id (id): int?`, `State (state): MaxioAdvancedBilling.Models.Enums.SubscriptionState?`, `Product (product): Product?` (null for component-built subs), `ProductPriceInCents (product_price_in_cents): long?`, `NextAssessmentAt (next_assessment_at): DateTimeOffset?`, `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?`, `Reference`, `Customer` | Case A `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`: `TryGetErrorListResponse1(out MaxioAdvancedBilling.Models.ErrorListResponse1?)` [422] (`Errors: wire "errors"`); `TryGetRawError` | none | `map/operations/Subscriptions.md`; `Requests/Subscriptions/CreateSubscriptionOperationRequest.cs`; `Models/CreateSubscriptionRequest.cs`, `Models/CreateSubscription.cs`, `Models/Subscription.cs`; rules `subscriptions.md` createSubscription.* |
| `client.Subscriptions` | `Task<SubscriptionResponse> FindSubscription(MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest request, ...)` | `Reference: string?` (optional on the record, but the operation is a lookup by it: always set) | none | `SubscriptionResponse.Subscription` as above | Case A `ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`: `TryGetNoContent(out RawError?)` [404]; `TryGetRawError` | none | `map/operations/Subscriptions.md`; `Requests/Subscriptions/FindSubscriptionRequest.cs` |
| `client.Subscriptions` | `Task<SubscriptionResponse> ReadSubscription(MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest request, ...)` | `SubscriptionId: int, required` (Maxio id, taken from the app store row); optional `Include` | none | `SubscriptionResponse.Subscription` fields as above | Case B `ApiException<RawError>` | none | `map/operations/Subscriptions.md` (record file `Requests/Subscriptions/ReadSubscriptionRequest.cs`; read its `SubscriptionId` type before coding, the page lists only the name) |

Namespaces: `MaxioAdvancedBilling` (client, options), `MaxioAdvancedBilling.Servers` (`ServerEnvironment`), `MaxioAdvancedBilling.Core.Authentication.Basic` (`BasicAuthCredentials`), `MaxioAdvancedBilling.Core.Configuration` (`RetryOptions`, `RequestOptions`), `MaxioAdvancedBilling.Core.Exceptions` (`ApiException<T>`, `SdkException` family), `MaxioAdvancedBilling.Core.ErrorResponse` (`RawError`), `MaxioAdvancedBilling.Errors`, `MaxioAdvancedBilling.Models`, `MaxioAdvancedBilling.Models.Enums`, `MaxioAdvancedBilling.Requests.<Controller>`. Source `sdk-map.md`.

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The plan handle accepted by `POST /api/subscriptions` (-> `CreateSubscription.ProductHandle`) must be the `Product.Handle` of a non-archived product the family's plan listing returns | `Subscriptions.CreateSubscription` <- `ProductFamilies.ListProductsForProductFamily` (path `handle:{Maxio:ProductFamilyHandle}`) | in the subscribe service, before the claim row and before `CreateCustomer`/`CreateSubscription`; the listing is read fresh (paged until a short page) on every subscribe; unknown handle -> 400/422 to the caller, no Maxio write |
| The Maxio id used by `ReadSubscription` for `GET /api/my-subscriptions` must be one this application stored from `CreateSubscription` for that caller | `Subscriptions.ReadSubscription` <- `Subscriptions.CreateSubscription` (stored row) | in the my-subscriptions query: ids come only from the caller's own rows, never from the request |
| `customer_reference`/`CustomerId` passed to `CreateSubscription` must be the customer this application ensured (reference = eShop user id) | `Subscriptions.CreateSubscription` <- `Customers.ReadCustomerByReference` / `Customers.CreateCustomer` | in the subscribe service, after the customer step, before `CreateSubscription` |

### Enum values needed (source `Models/Enums/*.cs`)

- `SubscriptionState` (open string enum; static members): Pending, FailedToCreate, Trialing, Assessing, Active, SoftFailure, PastDue, Suspended, Canceled, Expired, Paused, Unpaid, TrialEnded, OnHold, AwaitingSignup. Resolve unknown via `TryGetKnownValue`/`Match`, never assume closed.
- `CollectionMethod`: Automatic, Remittance, Prepaid, Invoice.

### Client construction / auth / server facts (source `sdk-map.md`)

- `new MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBillingClientOptions)`; DI helper `services.AddMaxioAdvancedBillingClient(options => ...)`.
- Auth: HTTP Basic: `options.BasicAuth = new BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }`. Env fallback vars exist (`MAXIO_ADVANCED_BILLING_BASIC_AUTH_USERNAME/PASSWORD`) but the task binds `Maxio:ApiKey` via `IConfiguration`; set it in code, so the code value wins.
- Environments: `ServerEnvironment.Us` (default, `https://{site}.chargify.com`), `ServerEnvironment.Eu` (`https://{site}.ebilling.maxio.com`). Site variable defaults to the literal `"subdomain"`: set `options.Server.Production.Us.Site = Maxio:Subdomain`. Verbatim base override: `options.Server.Production.Us.BaseUrl = Maxio:BaseUrl` when set (override point per map). Server groups: `Production` (all five operations here) and `Ebb` (events.chargify.com; NOT touched).
- Options with defaults: `Retry` (RetryOptions: StatusCodesToRetry 408,425,429,500,502,503,504; IdempotentMethods GET,HEAD,PUT,DELETE,OPTIONS; MaxRetries 3; Delay 1 s; BackoffFactor 2; MaxJitter 500 ms), `Timeout` (per-attempt), `Logging`, `Hooks`.

## 3. Trap notes

| Step | Hazard | Pointer |
| --- | --- | --- |
| 1, 3 | `Server.Production.<Env>.Site` is separate from base URL, and a value in the wrong environment group is silently ignored by operations on the other group; `Environment` default is Us | MUST load maxio:dotnet-configuration-resilience |
| 1 | The client's `HttpClient` timeout interacts with the options timeout; one is per attempt only, so a call can far exceed the number you think you set | MUST load maxio:dotnet-configuration-resilience |
| 1 | Credential placeholders/null credential produce `AuthSchemeException` on first call, not at startup | MUST load maxio:dotnet-authentication |
| 1 | DI registration builds options once at first resolve and captures them | MUST load maxio:dotnet-client-initialization |
| 2 | List returns a plain list with no "more pages" signal; `PerPage` has a max and a default; archived plans are excluded by default | MUST load maxio:dotnet-calling-endpoints |
| 3 | `CreateSubscription`/`CreateCustomer` are POST: whether the SDK resends them after a 5xx/timeout is decided by `RetryOptions`, and the injected `Idempotency-Key` header deduplicates nothing | MUST load maxio:dotnet-configuration-resilience |
| 3 | `SubscriptionResponse.Subscription` is nullable while `CustomerResponse.Customer` is required; open string enums need `Match`/`TryGetKnownValue`, and `CreateSubscription` has `string?` members for some numeric/bool-looking fields | MUST load maxio:dotnet-models |
| 3 | Not-found on `ReadCustomerByReference` arrives as an exception, not a null | MUST load maxio:dotnet-error-handling |
| 6 | Stubbing the SDK: HttpClient stub seam, constructing SDK exceptions directly | MUST load maxio:dotnet-testing |

## 4. REQUIRED READING (load before implementation)

- maxio:dotnet-error-handling: every Maxio call's catch ladder and the error mapping to HTTP
- maxio:dotnet-client-initialization: step 1 DI registration
- maxio:dotnet-authentication: step 1 credentials and fail-fast
- maxio:dotnet-configuration-resilience: steps 1 and 3 timeouts, retries, base URL, logging
- maxio:dotnet-calling-endpoints: steps 2-4 request records, cancellation
- maxio:dotnet-models: steps 2-4 payloads and open enums
- maxio:dotnet-testing: step 6

Hazard row (verbatim): a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Bind `Maxio:` via an options class with `ValidateOnStart` (or an explicit startup check in `Program.cs`): `ApiKey`, `Subdomain`, `ProductFamilyHandle` must be non-blank (all three, a blank is not a missing one); `BaseUrl` optional but if set must be an absolute https/http URI. Host refuses to start otherwise. Password is the constant `x` per the map, not configured. Source: `sdk-map.md` Servers & auth. |
| 2 | Secret sourcing & rotation | `Maxio:ApiKey` comes from user-secrets / environment (`Maxio__ApiKey`) / key vault through `IConfiguration`; never in repo files (appsettings carry no value, `Maxio` section keys absent or empty placeholders without the key). Options are built once when the singleton client is first resolved, so rotation needs a process restart (accepted; no live rotation). |
| 3 | Total timeout budget | Target: a request to our endpoint completes or fails within 30 s. Enforce with `options.Timeout` per attempt of 8 s, `MaxRetries` of 2 on idempotent GETs only, plus a per-request `CancellationTokenSource.CancelAfter(25 s)` linked to the request token, passed to every SDK call. Subscribe makes up to 4 sequential Maxio calls, so the overall cap is the linked CTS, not the SDK knob. YOUR CALL numbers - decided at implementation. |
| 4 | Write-retry ownership | `RetryOptions.IdempotentMethods` default excludes POST, so `CreateCustomer` and `CreateSubscription` are NOT resent by the SDK; keep that (do not add POST to the list). GETs (`ListProductsForProductFamily`, `ReadCustomerByReference`, `FindSubscription`, `ReadSubscription`) may be resent by the SDK. App does not resend writes itself either; the user's retry goes through the claim + reconcile path. |
| 5 | Idempotency & ambiguous writes | `CreateCustomer`: real key = `CreateCustomer.Reference` (rule createCustomer.1: same reference refused/duplicate), looked up with `ReadCustomerByReference`; no `uniqueness_token` member exists on the request record (docs describe it, the generated model has only `AdditionalProperties`; not used). `CreateSubscription`: no real key; `CreateSubscription.Reference` is stored on the subscription and findable via `FindSubscription` (reconciliation path). Reference format (YOUR CALL): `eshop-sub-{userId}-{planHandle}`. The `Idempotency-Key` header is not cited as a key. |
| 6 | Observability | `ILogger` structured logs: Information on subscribe start/success (userId, planHandle, maxio customer id, subscription id), Warning on 4xx mapped from Maxio and on reconciliation, Error on 5xx/timeouts/unexpected. From Maxio errors log `ex.StatusCode`, for typed 422 the `Errors` text, for `RawError` `StatusCode` plus a truncated `ReadAsString()` (no api key). The Maxio error bodies in the map expose no correlation id member beyond what the 429 text carries (rule every-request.24 "reference"), so log the raw body snippet and our own `HttpContext.TraceIdentifier` as the correlation id. SDK logging via `LoggerFactory` from DI. |
| 7 | Sensitive data | Customer name/email are PII; no card data in scope (no payment profile). `Logging.LogRequestBody` stays off; `LoggerFactory` assigned explicitly (DI helper supplies the container's); do not set `MAXIO_ADVANCED_BILLING_LOG` to `trace` in any deployment; app logs never echo request bodies or the api key. |
| 8 | Environment selection | Group `Production` only. Test/dev: sandbox site via `Maxio:Subdomain` (US `https://{subdomain}.chargify.com`; the SDK declares no sandbox environment, the sandbox is a separate site). `Maxio:BaseUrl`, when set, is used verbatim as the base address (set `options.Server.Production.Us.BaseUrl`; for tests point it at a stub). EU accounts need `ServerEnvironment.Eu`, which the task's four keys do not select: Assumption in §6. |
| 9 | Duplicate prevention under concurrency | See DUPLICATE CLAIMS. |
| 10 | Partial results | See PAGED READS. |
| 11 | Unknown outcomes | See UNKNOWN OUTCOMES. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| Subscribe: `Customers.CreateCustomer` + `Subscriptions.CreateSubscription` | App-owned EF store (EF Core, in-memory when `UseOnlyInMemoryDatabase=true`): table `UserSubscription`, one row per (userId, planHandle) claimed BEFORE any SDK write, status `Pending` | Composite primary key `(UserId, PlanHandle)` (primary key chosen because in-memory EF enforces it; a unique index may not be). If one-active-subscription-per-user is wanted instead the key is `UserId` alone: YOUR CALL, default (UserId, PlanHandle) | `catch (DbUpdateException)` (and EF in-memory `ArgumentException` for duplicate key on Add, check at implementation) around the claim `SaveChangesAsync`; on rejection return the existing row's result (200/409) with no SDK call; released (row deleted) if Maxio refuses the call with a definitive 4xx | `SubscriptionService.SubscribeAsync`: claim write `_db.SaveChangesAsync` (claim), then `MaxioBillingGateway.CreateSubscriptionAsync`; rejection caught in the `catch (Exception ex) when (DbUpdateException or ArgumentException or InvalidOperationException)` -> `HandleExistingClaimAsync`; release in `ReleaseClaimAsync` |
| `Customers.CreateCustomer` | Same claim row covers it (customer created only by the claimant); a separate customer row is not needed because `Reference` = userId makes Maxio refuse a second customer | Maxio refuses second customer with same reference (rule createCustomer.1) plus read-before-create via `ReadCustomerByReference` | `ApiException<CreateCustomerError>` (422) -> re-read by reference | `MaxioBillingGateway.EnsureCustomerAsync`: `TryReadCustomerAsync` (read-first), then `Customers.CreateCustomer` with the catch that re-reads |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` for `GET /api/subscription-plans` and the subscribe validation | `PerPage` max 200 (default 20); app walks pages with `PerPage=200` and a hard page cap of 10 | The response DTO carries a `Truncated: bool` field set true if the cap is hit while the last page was still full; subscribe validation treats a cap hit as 503 rather than "unknown plan" | `MaxioBillingGateway.ListPlansAsync` sets `PlanList.Truncated`; `SubscriptionService.SubscribeAsync` maps it to 503 |
| `GET /api/my-subscriptions` | app store rows for one user (small); `ReadSubscription` per row, no paging | `MySubscriptionsResponse.Unavailable` list of rows whose live read failed (returns stored data, marks `LiveStateAvailable: false`) | `SubscriptionService.ReadLiveOrStoredAsync` sets `SubscriptionDto.LiveStateAvailable` (field is `liveStateAvailable` per item; no separate list) |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `Customers.CreateCustomer` | `Customers.ReadCustomerByReference` | `Reference` = eShop user id (Identity user id) | `MaxioBillingGateway.EnsureCustomerAsync` catch -> `TryReadCustomerAsync` | covered by the customer path in `SubscriptionEndpointsTest.SubscribeCreatesCustomerAndSubscriptionOnceAndIsIdempotent` (read-first); no dedicated connection-failure test for customer create |
| `Subscriptions.CreateSubscription` | `Subscriptions.FindSubscription` | `Reference` = `eshop-sub-{userId}-{planHandle}`; if the row remains `Pending` after an unconfirmed failure, the claim row stays and is settled by the same re-read on the next subscribe call | `MaxioBillingGateway.CreateSubscriptionAsync` catch (`SdkConnectionException`/2xx `ResponseDeserializationException`) -> `FindByReferenceInternalAsync`, else `UnknownOutcomeException` -> claim kept Pending -> `SubscriptionService.HandleExistingClaimAsync` settles it | `DroppedConnectionAfterMaxioActedIsReconciledByReference`, `DroppedConnectionWithNothingFoundLeavesAnUnknownClaimSettledLater` |

## 6. Assumptions & Blockers (settled at implementation)

- **Payment method (was a Blocker): resolved.** First live run: `CreateSubscription` without a payment method returned 422 ("No payment method was on file for the $299.00 balance"). Decision: send `PaymentCollectionMethod = CollectionMethod.Remittance` (`MaxioBillingGateway.CreateSubscriptionAsync`); verified live against the sandbox: subscription is created `active` with a next billing date, no card capture.
- **Caller identity / customer names (decided):** JWT `Name` -> `UserManager.FindByNameAsync` (`SubscriptionService.RequireUserAsync`); `ApplicationUser.Id` is the Maxio customer `reference`; `Email` is the customer email; first/last name come from the optional request body, else the email local part / user name.
- **Server group (decided):** `Maxio:Subdomain` -> `Server.Production.Us.Site`; `Maxio:BaseUrl`, when set, -> `Server.Production.Us.BaseUrl` verbatim (`Program.cs`). EU not selectable with the four keys.
- **ReadCustomerByReference not-found = 404 (confirmed by live run):** `MaxioBillingGateway.TryReadCustomerAsync`.
- **Next billing date:** `Subscription.NextAssessmentAt`, fallback `CurrentPeriodEndsAt` (`MaxioBillingGateway.ToDto`).
- **Store (YOUR CALL, decided):** `UserSubscription` entity (ApplicationCore) in a separate `SubscriptionContext` (Infrastructure), in-memory when `UseOnlyInMemoryDatabase=true`, else SQL Server `ConnectionStrings:SubscriptionConnection` (falls back to `CatalogConnection`), created by `EnsureCreatedAsync` at startup (`Program.cs`). Primary key `(UserId, PlanHandle)`.
- **Timeout numbers (YOUR CALL, decided):** SDK `Timeout` 8 s/attempt, `MaxRetries` 2 (`Program.cs`); total budget 25 s per Maxio operation group via linked `CancellationTokenSource` (`MaxioBillingGateway.Budget`, `Guard`).
- **Subscription reference format (YOUR CALL, decided):** `eshop-sub-{userId}-{planHandle}` (`SubscriptionService.SubscribeAsync`).
- **Claim key (YOUR CALL, decided):** `(UserId, PlanHandle)`: a user may hold one subscription per plan.
- **Error mapping (decided):** `SubscriptionResults.Failure` (single mapping) — unknown plan 400, Maxio 4xx about the request 422, in-progress duplicate 409, unknown outcome / unreachable 503, our credentials/quota/5xx 502, timeout 504.
- **Scope:** Subscribe hero flow and the three endpoints only; no cancel/change/usage/webhooks; metered `api-call` component unused.
