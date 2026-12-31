# Maxio Advanced Billing integration plan

## 1. Scope & sequence

1. Configure a singleton `MaxioAdvancedBillingClient` in PublicApi using `CreateCustomer`, `ReadCustomerByReference`, `ListCustomerSubscriptions`, `ListProductsForProductFamily`, `CreateSubscription`, and `FindSubscription` from the map pages below.
2. Add persistent customer and enrollment claims in the existing Identity database. Commit each primary-key claim before its Maxio write; retain unresolved claims after ambiguous results and reconcile by the stable Maxio reference.
3. Add JWT-protected `/api/subscription-plans`, `/api/subscriptions`, and `/api/my-subscriptions`. List plans from the configured family, validate submitted handles against that list, choose the highest-priced listed plan when `planHandle` is omitted (the seeded Pro plan), and project Maxio's subscription state, price, and period end.
4. Load credentials into PublicApi user-secrets, restore/build, exercise the sandbox flow through PublicApi, and run the repository tests.

## 2. CONTRACT SHEET

Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.

Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

| Operation / controller | Signature | Request record and relevant members | Body model and relevant fields | Response envelope and fields read | Error | Pagination | Source |
|---|---|---|---|---|---|---|---|
| `ProductFamilies.ListProductsForProductFamily` | `ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: `ProductFamilyId: string, required`; `Page: int, optional default 1`; `PerPage: int, optional default 20` (set 200). Other date/filter/include fields omitted. | none | `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>`; read required `ProductResponse.Product`; relevant inner fields: `Id (id): int?`, `Name (name): string?`, `Handle (handle): string?`, `Description (description): string?`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): MaxioAdvancedBilling.Models.Enums.IntervalUnit?`. | Case A `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`; `TryGetString` [404], `TryGetRawError` fallback. | Page-based, request record documents `page` and max `per_page=200`; app cap 20 pages, surface `hasMore`. | `map/operations/ProductFamilies.md` |
| `Customers.ReadCustomerByReference` | `ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`: `Reference: string, required`. | none | `MaxioAdvancedBilling.Models.CustomerResponse` → required `Customer`; read `Customer.Id (id): int?`. | Case B `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; `StatusCode`, `ReadAsBytes()`, `ReadAsString()`, `ReadAsJson<T>()`. A 404 is absence. | none | `map/operations/Customers.md` |
| `Customers.CreateCustomer` | `CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest`: `Body: CreateCustomerRequest?, optional in generated record; set it`. | `MaxioAdvancedBilling.Models.CreateCustomerRequest.Customer: CreateCustomer, required`; `CreateCustomer.FirstName (first_name): string, required`; `LastName (last_name): string, required`; `Email (email): string, required`; `Reference (reference): string?, optional`. Other customer fields omitted. | `MaxioAdvancedBilling.Models.CustomerResponse` → required `Customer`; read nullable `Customer.Id`. | Case A `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`; `TryGetCustomerErrorResponseModel` [422], `TryGetRawError` fallback. | none | `map/operations/Customers.md` |
| `Customers.ListCustomerSubscriptions` | `ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest`: `CustomerId: int, required`. | none | `IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>`; each wrapper has optional `Subscription (subscription): MaxioAdvancedBilling.Models.Subscription?`. Read `Id (id): int?`, `State (state): MaxioAdvancedBilling.Models.Enums.SubscriptionState?`, `ProductPriceInCents (product_price_in_cents): long?`, `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?`, `NextAssessmentAt (next_assessment_at): DateTimeOffset?`, `Currency (currency): string?`, `Product (product): MaxioAdvancedBilling.Models.Product?` → `Handle (handle): string?`, `Name (name): string?`, `PriceInCents (price_in_cents): long?`. | Case B `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; `StatusCode`, `ReadAsBytes()`, `ReadAsString()`, `ReadAsJson<T>()`. | none | `map/operations/Customers.md` |
| `Subscriptions.CreateSubscription` | `CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest`: `Body: CreateSubscriptionRequest?, optional in generated record; set it`. | `MaxioAdvancedBilling.Models.CreateSubscriptionRequest.Subscription: CreateSubscription, required`; used fields `ProductHandle (product_handle): string?`, `CustomerId (customer_id): int?`, `Reference (reference): string?`, and `PaymentCollectionMethod (payment_collection_method): CollectionMethod?` (all optional; set all four). Payment collection is explicitly `CollectionMethod.Invoice` so the no-card flow can enroll on the configured legacy Statements site. Payment data omitted. | `MaxioAdvancedBilling.Models.SubscriptionResponse` → optional `Subscription (subscription): MaxioAdvancedBilling.Models.Subscription?`; read the same fields as `ListCustomerSubscriptions`. | Case A `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`; `TryGetErrorListResponseModel` [422], `TryGetRawError` fallback. | none | `map/operations/Subscriptions.md` |
| `Subscriptions.FindSubscription` | `FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest`: `Reference: string?, optional; set it`. | none | `MaxioAdvancedBilling.Models.SubscriptionResponse` → optional `Subscription (subscription): MaxioAdvancedBilling.Models.Subscription?`; read the same fields as `ListCustomerSubscriptions`. | Case A `ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`; `TryGetNoContent` [404], `TryGetRawError` fallback. | none | `map/operations/Subscriptions.md` |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
|---|---|---|
| A submitted product handle must be one returned from the configured family. | `CreateSubscription` ← `ListProductsForProductFamily` | Before `CreateSubscription`, `SubscriptionBillingService` matches the exact handle against the fully paged configured-family list. |
| The customer ID used for enrollment/listing must be the ID returned by Maxio for this eShop user's stable customer reference. | `CreateSubscription` and `ListCustomerSubscriptions` ← `CreateCustomer` or `ReadCustomerByReference` | `SubscriptionBillingService.EnsureCustomerAsync` stores/returns only the customer resolved by that reference. |

#### Enums and client

| Enum | C# values used | Source |
|---|---|---|
| `MaxioAdvancedBilling.Servers.ServerEnvironment` | `Us`, `Eu` | `src/MaxioAdvancedBilling/Servers/ServerEnvironment.cs` |
| `MaxioAdvancedBilling.Models.Enums.IntervalUnit` | `Day`, `Month`; unknown wire values remain open and are returned through `.Value` | `src/MaxioAdvancedBilling/Models/Enums/IntervalUnit.cs` |
| `MaxioAdvancedBilling.Models.Enums.SubscriptionState` | `Pending`, `FailedToCreate`, `Trialing`, `Assessing`, `Active`, `SoftFailure`, `PastDue`, `Suspended`, `Canceled`, `Expired`, `Paused`, `Unpaid`, `TrialEnded`, `OnHold`, `AwaitingSignup`; unknown wire values remain open and are returned through `.Value` | `src/MaxioAdvancedBilling/Models/Enums/SubscriptionState.cs` |
| `MaxioAdvancedBilling.Models.Enums.CollectionMethod` | `Invoice` serializes as `invoice`; the SDK also declares `Automatic`, `Remittance`, and `Prepaid` | `src/MaxioAdvancedBilling/Models/Enums/CollectionMethod.cs` |

The SDK uses `MaxioAdvancedBilling.MaxioAdvancedBillingClient`, `MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions`, `MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials`, `MaxioAdvancedBilling.Core.Configuration.RetryOptions`, `MaxioAdvancedBilling.Core.Configuration.LoggingOptions`, `MaxioAdvancedBilling.Core.RequestOptions`, and `MaxioAdvancedBilling.Core.Exceptions.ResponseDeserializationException` / `SdkException` family.

HTTP Basic uses `BasicAuth.Username` for the API key and `BasicAuth.Password` for the SDK-documented fixed Basic-auth second part. Validate the bound `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle` before startup. Resolve `MAXIO_ENVIRONMENT` as the SDK's US/EU server region; only the `Production` server group is used. The SDK map has no distinct sandbox server environment: use the supplied sandbox site/subdomain and sandbox credentials, deriving the host from the SDK's `Production` US/EU template. Set `Server.Production.{Us|Eu}.BaseUrl` to `Maxio:BaseUrl` verbatim when present; otherwise set its `Site` to `Maxio:Subdomain`. No `Ebb` operation is in scope.

### Trap notes

- Client registration: the SDK client is long-lived and captures options at first resolution; handler lifetime and DNS need deliberate configuration — **MUST load maxio-advanced-billing:dotnet-client-initialization**.
- Credentials: the SDK uses HTTP Basic with two required credential parts and request-time fallback can hide a startup configuration fault — **MUST load maxio-advanced-billing:dotnet-authentication**.
- Calls: one request record carries all inputs and a skipped `RequestOptions` position can misplace cancellation — **MUST load maxio-advanced-billing:dotnet-calling-endpoints**.
- Models: subscription state is an SDK enum and response members are nullable — **MUST load maxio-advanced-billing:dotnet-models**.
- Errors: typed and raw errors differ, and unreadable success/error bodies are a separate exception — **MUST load maxio-advanced-billing:dotnet-error-handling**.
- Retries, timeout, custom base URL, page cap, and body logging can change duplicate-write risk, call budgets, and PII exposure — **MUST load maxio-advanced-billing:dotnet-configuration-resilience**.
- SDK behavior tests must use a controlled HTTP handler and must distinguish a provider response from a dropped connection — **MUST load maxio-advanced-billing:dotnet-testing**.

### REQUIRED READING

- `maxio-advanced-billing:dotnet-client-initialization` · singleton client, HttpClient and server configuration.
- `maxio-advanced-billing:dotnet-authentication` · Basic credentials and fail-fast validation.
- `maxio-advanced-billing:dotnet-calling-endpoints` · request records and calls.
- `maxio-advanced-billing:dotnet-models` · enum and nullable model handling.
- `maxio-advanced-billing:dotnet-error-handling` · shared exception boundary and status mapping.
- `maxio-advanced-billing:dotnet-configuration-resilience` · retries, deadlines, pagination, logging and BaseUrl.
- `maxio-advanced-billing:dotnet-testing` · SDK tests through HTTP handler seam.

Hazard: a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

### 5. PRODUCTION READINESS

| # | Concern | Decision |
|---|---|---|
| 1 | Credential fail-fast | Bind the exact `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, and optional `Maxio:BaseUrl` keys. Validate the first three as nonblank at startup, validate BaseUrl as absolute if present, and validate `MAXIO_ENVIRONMENT` before client construction. Never log values. |
| 2 | Secret sourcing & rotation | Local values come from PublicApi user-secrets; deployed values come from the host secret/config provider. The DI singleton builds settings/client once at first resolution; API-key rotation takes effect after process restart. |
| 3 | Total timeout budget | Each billing HTTP request has a 55-second overall cancellation budget in the service; SDK `Timeout` is 4 seconds per attempt. Reads retain one retry with short backoff. |
| 4 | Retry decision, reads and writes | GET reads use `Retry.MaxRetries = 1`. Both POST writes pass `RequestOptions.MaxRetries = 0`, including statuses the SDK retries by default. |
| 5 | Idempotency & ambiguous writes | `CreateCustomer` and `CreateSubscription` have no real idempotency member in their request records. Stable body `Reference` values are lookup references, not claimed provider deduplication. Reconcile through `ReadCustomerByReference` / `FindSubscription`; do not issue a second POST while a durable claim is unresolved. |
| 6 | Observability | SDK request/response and retry events use the host `ILoggerFactory`; request/response headers and bodies stay off. Application logs use operation, provider status, and a one-way user correlation hash. Typed error payloads expose error text but no declared correlation-ID field, so no provider body correlation ID is available to log; do not log raw bodies. |
| 7 | Sensitive data | Customer JSON contains first name, last name and email. Explicitly set `Logging.LogRequestBody = false`, assign `Logging.LoggerFactory`, and never add customer payloads to application logs. |
| 8 | Environment selection | Only the `Production` server group is touched by these operations. Select its `Us` or `Eu` member from `MAXIO_ENVIRONMENT`; use the supplied sandbox site/key. Use `Maxio:BaseUrl` verbatim when configured, otherwise the SDK's region template plus `Maxio:Subdomain`. The map declares no separate sandbox environment. |
| 9 | Duplicate prevention under concurrency | A database primary key on user ID rejects a second customer claim; another primary key on user ID rejects a second enrollment claim. The claim is committed before its provider POST. Exact code locations are recorded in DUPLICATE CLAIMS after compilation. |
| 10 | Partial results | Product listing stops after 20 pages of 200. `hasMore` in the plans response tells the caller when the provider list was capped; subscribe returns unavailable rather than treating a capped miss as a definite not-found. |
| 11 | Unknown outcomes | Keep a claim in `Pending` if a POST connection/timeout or unreadable 2xx result is ambiguous. Re-read the provider by the stable reference in the failing write's catch and on later requests; persist the returned ID when found. If the provider still reports absence, return an explicit unresolved outcome and retain the claim to prevent a duplicate write. |
| 12 | Missing local records | `GET /api/my-subscriptions` resolves a missing customer mapping through `ReadCustomerByReference` before returning no subscriptions; only provider 404 means no remote customer. |

#### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
|---|---|---|---|---|
| CreateCustomer | AppIdentityDbContext customer-link row, primary key eShop user ID | SQL primary-key conflict; EF InMemory duplicate-key `ArgumentException` | `catch (Exception ex) when (IsClaimConflict(ex))`; reload and reconcile the winner | `SubscriptionBillingService.EnsureCustomerAsync`, `InsertOrReconcileCustomerLinkAsync`, `IsClaimConflict` |
| CreateSubscription | AppIdentityDbContext enrollment row, primary key eShop user ID | SQL primary-key conflict; EF InMemory duplicate-key `ArgumentException` | `catch (Exception ex) when (IsClaimConflict(ex))`; reload and reconcile the winner | `SubscriptionBillingService.SubscribeCoreAsync`, `InsertOrReconcileEnrollmentAsync`, `IsClaimConflict` |

#### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
|---|---|---|---|
| ListProductsForProductFamily | 20 pages × `PerPage = 200` | Plans response `HasMore` / JSON `hasMore`; write lookup treats a capped miss as unavailable | `SubscriptionBillingService.GetCatalogAsync`, `SelectPlan`, `SubscriptionPlansEndpoint` |

#### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
|---|---|---|---|---|
| CreateCustomer | ReadCustomerByReference | Stable eShop user reference stored in `Customer.Reference` | `EnsureCustomerAsync` catches SDK connection/timeout failures and calls `ReconcileCustomerAfterWriteAsync`; unresolved writes keep the claim and return `outcomeUnknown=true` | `SubscriptionUnknownOutcomeTests.CreateCustomerConnectionFailureLeavesClaimAndDoesNotPostAgain` |
| CreateSubscription | FindSubscription | Stable eShop user reference stored in `CreateSubscription.Reference` | `SubscribeCoreAsync` catches SDK connection/timeout failures and calls `ReconcileSubscriptionAfterWriteAsync`; unresolved writes keep the claim and return `outcomeUnknown=true` | `SubscriptionUnknownOutcomeTests.CreateSubscriptionConnectionFailureLeavesClaimAndDoesNotPostAgain` |

## 6. Assumptions & Blockers

- The eShop identity comes from the token's `ClaimTypes.Name` username and is resolved with `UserManager<ApplicationUser>`. `ApplicationUser` has email but no name fields, so Maxio's required first/last names use a generic eShop customer label while the Maxio customer reference carries the eShop user ID.
- The billing capability allows one Maxio subscription per eShop user. Repeating the same request returns/reconciles that enrollment; attempting another plan after an enrollment exists returns conflict because plan changes/cancellation are outside this task.
- `POST /api/subscriptions` accepts an optional `planHandle`; when omitted, it chooses the highest-priced plan returned from the configured family, which selects the seeded Pro plan without hard-coding a catalog handle or numeric ID.
- SQL-backed deployment uses the existing AppIdentity database and receives a migration for the two new billing tables. `UseOnlyInMemoryDatabase=true` keeps mapping only for one process run, as described in the task.
- A provider lookup by stable reference can reconcile a write after it becomes visible. An unresolved ambiguous write remains locked and visible as an unknown result rather than risking a duplicate.
- Live sandbox verification initially received a 422 for automatic collection without a payment method, despite the seeded plan setting. `CreateSubscription` now explicitly uses `CollectionMethod.Invoice` on this legacy Statements site; the live flow returned an active Pro subscription at 29,900 cents with USD and a next assessment date, without card data.

## 7. Source labels

Each contract row's source label is its controller operation map page. The operation page's `Type sources` table is the locator for each request, body, response, and error source named in that row; all type details above were read from those named source files under the plugin SDK root. The only uncited provider behavior is live visibility timing for a newly created reference, handled as unresolved rather than assumed.

