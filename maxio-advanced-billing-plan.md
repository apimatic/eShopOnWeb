# Maxio Advanced Billing plan

## Scope & sequence

1. Bind and validate the `Maxio` settings, select the SDK server from `MAXIO_ENVIRONMENT`, and register one long-lived client. Uses HTTP Basic on `Production` only.
2. Browse plans with `ProductFamilies.ListProductsForProductFamily`, passing the configured family handle in the SDK's documented handle form. Walk pages and report a capped result.
3. Add authenticated PublicApi endpoints for plan listing, subscription enrollment, and the caller's subscriptions. The caller identity is resolved from the JWT's name claim to the local Identity user.
4. Ensure a Maxio customer using a deterministic reference, then enroll only a product handle returned from step 2. Store local customer and subscription claims before each Maxio write; reconcile uncertain writes by reference.
5. Add identity-context schema migration and API documentation. Build and run the sandbox subscription flow.

## CONTRACT SHEET

**WARNING:** Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.

**WARNING:** Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

| Operation | Signature · request record and fields | Body model and fields | Response envelope and fields read | Error · pagination | Source |
|---|---|---|---|---|---|
| `ProductFamilies.ListProductsForProductFamily` | `Task<IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>> ListProductsForProductFamily(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)`; `ProductFamilyId: string required` (numeric ID or a family handle prefixed `handle:`), `Page: int = 1`, `PerPage: int = 20` (maximum 200), `IncludeArchived: bool?`, other filters optional. | None. | Each `ProductResponse.Product: MaxioAdvancedBilling.Models.Product` supplies `Id`, `Name`, `Handle`, `Description`, `PriceInCents`, `Interval`, `IntervalUnit`, and `ArchivedAt`; the API exposes handle/name/price/cadence only. The product model declares no currency member. | Case A `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`; `TryGetString` [404], `TryGetRawError` fallback. Manual page-number loop, no SDK pager. | `map/operations/ProductFamilies.md`; request and response shapes: `src/MaxioAdvancedBilling/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`, `src/MaxioAdvancedBilling/Models/ProductResponse.cs`, `src/MaxioAdvancedBilling/Models/Product.cs`, `src/MaxioAdvancedBilling/Errors/ListProductsForProductFamilyError.cs` |
| `Customers.ReadCustomerByReference` | `Task<MaxioAdvancedBilling.Models.CustomerResponse> ReadCustomerByReference(MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)`; `Reference: string required`. | None. | `CustomerResponse.Customer: MaxioAdvancedBilling.Models.Customer`; read `Id`, `Reference`, `Email`. | Case B `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; no pagination. | `map/operations/Customers.md`; request/response shapes: `src/MaxioAdvancedBilling/Requests/Customers/ReadCustomerByReferenceRequest.cs`, `src/MaxioAdvancedBilling/Models/CustomerResponse.cs`, `src/MaxioAdvancedBilling/Models/Customer.cs` |
| `Customers.CreateCustomer` | `Task<MaxioAdvancedBilling.Models.CustomerResponse> CreateCustomer(MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)`; wrapper `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?`. | `CreateCustomerRequest.Customer: MaxioAdvancedBilling.Models.CreateCustomer` required. `FirstName: string`, `LastName: string`, `Email: string` required; `Reference: string?`. | `CustomerResponse.Customer: MaxioAdvancedBilling.Models.Customer`; read `Id`, `Reference`. | Case A `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`; `TryGetCustomerErrorResponseModel` [422], `TryGetRawError` fallback; no pagination. No request-record idempotency member. | `map/operations/Customers.md`; request/body/response: `src/MaxioAdvancedBilling/Requests/Customers/CreateCustomerOperationRequest.cs`, `src/MaxioAdvancedBilling/Models/CreateCustomerRequest.cs`, `src/MaxioAdvancedBilling/Models/CreateCustomer.cs`, `src/MaxioAdvancedBilling/Models/CustomerResponse.cs`, `src/MaxioAdvancedBilling/Models/Customer.cs`, `src/MaxioAdvancedBilling/Errors/CreateCustomerError.cs` |
| `Subscriptions.FindSubscription` | `Task<MaxioAdvancedBilling.Models.SubscriptionResponse> FindSubscription(MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)`; `Reference: string?` (set by this app). | None. | `SubscriptionResponse.Subscription: MaxioAdvancedBilling.Models.Subscription?`; read `Id`, `Reference`, `State`, `Product`, `ProductPriceInCents`, `Currency`, `CurrentPeriodEndsAt`. | Case A `ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`; `TryGetNoContent` [404], `TryGetRawError` fallback; no pagination. | `map/operations/Subscriptions.md`; request/response/error: `src/MaxioAdvancedBilling/Requests/Subscriptions/FindSubscriptionRequest.cs`, `src/MaxioAdvancedBilling/Models/SubscriptionResponse.cs`, `src/MaxioAdvancedBilling/Models/Subscription.cs`, `src/MaxioAdvancedBilling/Errors/FindSubscriptionError.cs` |
| `Subscriptions.CreateSubscription` | `Task<MaxioAdvancedBilling.Models.SubscriptionResponse> CreateSubscription(MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)`; wrapper `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?`. | `CreateSubscriptionRequest.Subscription: MaxioAdvancedBilling.Models.CreateSubscription` required. `ProductHandle`, `CustomerId`, and `Reference` are set. `PaymentCollectionMethod` is explicitly `CollectionMethod.Invoice` so no card is charged during enrollment; all price/coupon/profile fields remain unset. | `SubscriptionResponse.Subscription: MaxioAdvancedBilling.Models.Subscription?`; read `Id`, `Reference`, `State`, `Product`, `ProductPriceInCents`, `Currency`, `CurrentPeriodEndsAt`. | Case A `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`; `TryGetErrorListResponseModel` [422], `TryGetRawError` fallback; no pagination. No request-record idempotency member. | `map/operations/Subscriptions.md`; request/body/response/error: `src/MaxioAdvancedBilling/Requests/Subscriptions/CreateSubscriptionOperationRequest.cs`, `src/MaxioAdvancedBilling/Models/CreateSubscriptionRequest.cs`, `src/MaxioAdvancedBilling/Models/CreateSubscription.cs`, `src/MaxioAdvancedBilling/Models/Enums/CollectionMethod.cs`, `src/MaxioAdvancedBilling/Models/SubscriptionResponse.cs`, `src/MaxioAdvancedBilling/Models/Subscription.cs`, `src/MaxioAdvancedBilling/Errors/CreateSubscriptionError.cs` |
| `Customers.ListCustomerSubscriptions` | `Task<IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>> ListCustomerSubscriptions(MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)`; `CustomerId: int required`. | None. | `IReadOnlyList<SubscriptionResponse>`; for each subscription read `Id`, `Reference`, `State`, `Product`, `ProductPriceInCents`, `Currency`, and `CurrentPeriodEndsAt`. | Case B `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; no pagination. | `map/operations/Customers.md`; request/response: `src/MaxioAdvancedBilling/Requests/Customers/ListCustomerSubscriptionsRequest.cs`, `src/MaxioAdvancedBilling/Models/SubscriptionResponse.cs`, `src/MaxioAdvancedBilling/Models/Subscription.cs` |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
|---|---|---|
| A `productHandle` accepted by enrollment must be in the current product-family list. | `Subscriptions.CreateSubscription` ← `ProductFamilies.ListProductsForProductFamily` | Before any claim or Maxio write, compare the submitted handle with the non-archived handles returned by the configured family lookup. |

### Client construction, auth, environment, and enum facts

- Client constructor: `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions)`.
- HTTP Basic: `MaxioAdvancedBillingClientOptions.BasicAuth` is `MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials`; `Username` is the API key and the SDK provider note specifies password `x`. Validate the API key and both credential members before the app starts.
- `ServerEnvironment.Us` and `ServerEnvironment.Eu` are the SDK's only hosting environments. `Production` templates are `https://{site}.chargify.com` (US) and `https://{site}.ebilling.maxio.com` (EU); `{site}` is configured through the server option. `Ebb` is `https://events.chargify.com/{site}` in both environments and is unused by these operations. The SDK has no sandbox enum; the supplied sandbox API key/subdomain select the sandbox site.
- If `Maxio:BaseUrl` is set, assign it verbatim to the selected `Production` server option. Otherwise set that option's site from `Maxio:Subdomain`. The selected SDK environment comes from `MAXIO_ENVIRONMENT` (`us` or `eu`).
- Every operation also accepts `MaxioAdvancedBilling.Core.RequestOptions`; reads retain one retry, while each provider write passes `MaxRetries = 0`. `MaxioAdvancedBilling.Core.Models.ApiResult<TResponse,TError>` is available through each `…AsResult` sibling.
- `CollectionMethod.Invoice` is sent on subscription enrollment so the provider creates an invoice without an immediate card charge. `IntervalUnit` and `SubscriptionState` are read as SDK open-string enums and returned as strings.

### Trap notes

- Family product pagination is page-number based and stops at the application's cap; losing the truncation signal can make a valid plan appear unavailable. MUST load `maxio-advanced-billing:dotnet-configuration-resilience`.
- The create request records do not carry provider idempotency keys; the SDK's generated `Idempotency-Key` changes on each call. Duplicate enrollments can create duplicate provider records. MUST load `maxio-advanced-billing:dotnet-getting-started`.
- Request-record properties and JSON body members are separate types with separate names; confusing them produces invalid calls or payloads. MUST load `maxio-advanced-billing:dotnet-calling-endpoints`.
- Product and subscription data use response envelopes and open-string enums; reading the wrapper or enum incorrectly loses the values the shopper needs. MUST load `maxio-advanced-billing:dotnet-models`.
- A typed API error does not cover connection failures or malformed response bodies. MUST load `maxio-advanced-billing:dotnet-error-handling`.
- SDK environment selection is captured at construction, while server overrides are per environment; a wrong environment node silently ignores the configured base URL. MUST load `maxio-advanced-billing:dotnet-configuration-resilience`.
- Customer create bodies contain personal data and must not appear in request-body logs. MUST load `maxio-advanced-billing:dotnet-getting-started`.
- The SDK owns neither the supplied `HttpClient` nor its lifetime; resolving a new client per request also discards the retry policy and connection pool. MUST load `maxio-advanced-billing:dotnet-client-initialization`.
- Basic auth has two required members; an absent API key otherwise fails on the first call. MUST load `maxio-advanced-billing:dotnet-authentication`.

### REQUIRED READING

- `maxio-advanced-billing:dotnet-integrate-maxio-advanced-billing` · plan-first workflow and integration gate.
- `maxio-advanced-billing:dotnet-getting-started` · map contracts, idempotency, sensitive data, and SDK source.
- `maxio-advanced-billing:dotnet-client-initialization` · client lifetime and DI registration.
- `maxio-advanced-billing:dotnet-authentication` · Basic auth and fail-fast validation.
- `maxio-advanced-billing:dotnet-calling-endpoints` · request records, result types, and cancellation.
- `maxio-advanced-billing:dotnet-models` · wrappers, response fields, enums, and unknown data.
- `maxio-advanced-billing:dotnet-error-handling` · API errors, transport failures, and deserialization failures.
- `maxio-advanced-billing:dotnet-configuration-resilience` · base URL, retries, timeouts, pagination, and logging.
- `maxio-advanced-billing:dotnet-testing` · SDK transport stubs and integration verification.

a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

### PRODUCTION READINESS

| # | Concern | Decision |
|---|---|---|
| 1 | Credential fail-fast | Bind `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle` from the `Maxio` section and validate each as nonblank with `ValidateOnStart`; set both HTTP Basic members before creating the client. |
| 2 | Secret sourcing & rotation | Local values are copied from the supplied environment variables into PublicApi user-secrets; deployments use a secret-backed `IConfiguration` provider. The singleton client/options are built once when first resolved; a key rotation takes effect after restart. |
| 3 | Total timeout budget | 30 seconds per incoming endpoint request, enforced by a linked cancellation token shared by every SDK call in that request. SDK `Timeout` is 5 seconds per attempt; it is not a whole-call bound. |
| 4 | Retry decision, reads and writes | Reads use one SDK retry with 250 ms backoff; both `CreateCustomer` and `CreateSubscription` pass `RequestOptions.MaxRetries = 0`. |
| 5 | Idempotency & ambiguous writes | Neither create record has a true idempotency member. Customer creation reconciles with `ReadCustomerByReference`; enrollment reconciles with `FindSubscription`, each by the stable app-generated reference. The generated request header is not treated as a key. |
| 6 | Observability | SDK request/status logs use the PublicApi `ILoggerFactory`; service outcomes log at Information, failures at Warning/Error with the PublicApi trace identifier and provider status. Error bodies are not copied to logs; generated typed error models in scope declare no provider correlation-id member, so the local trace identifier is the correlation value. |
| 7 | Sensitive data | Customer email and name are sent only in JSON bodies. SDK body logging and header logging stay off; the logger factory is explicitly assigned; app logs never include customer fields or response bodies. No form-body fields are used. |
| 8 | Environment selection | Only `Production` endpoints are used. `MAXIO_ENVIRONMENT` selects `ServerEnvironment.Us` or `.Eu`; the sandbox subdomain and API key are supplied by the sandbox environment. `Maxio:BaseUrl` overrides the selected Production URL verbatim. The SDK declares no Sandbox environment; `Ebb` is unused. |
| 9 | Duplicate prevention under concurrency | Durable EF primary-key claims are stored in `AppIdentityDbContext`: one customer link keyed by eShop user ID and one subscription claim keyed by the deterministic subscription reference derived from user ID plus product handle. The 64-character reference key remains within SQL Server's index limit. The in-memory provider preserves claims only until process restart. |
| 10 | Partial results | Product-family listing reads at most 1,000 products (five 200-item pages plus a lookahead page); the API's `isTruncated` field is true when additional products exist. |
| 11 | Unknown outcomes | If a create returns an ambiguous transport/timeout/deserialization result, read the customer/subscription back using its stable reference. If it is still absent, retain the claim as pending and return an accepted/pending result; later requests reconcile again and never replay the provider write. |
| 12 | Missing local records | `GET /api/my-subscriptions` resolves the customer at Maxio by the user-derived reference, then lists subscriptions from Maxio. A missing local customer/subscription link therefore does not cause a false empty answer. |
| 13 | No-card enrollment | `CreateSubscription` explicitly uses the SDK's `CollectionMethod.Invoice`; otherwise Maxio attempted to charge the immediate $299.00 balance even though the plan permits signup without a saved card. The sandbox flow returned an active subscription and USD invoice collection without card capture. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
|---|---|---|---|---|
| `Customers.CreateCustomer` | `AppIdentityDbContext.MaxioCustomerLinks`, primary key `UserId` | Duplicate primary key on the second insert | `DbUpdateException`/in-memory key conflict; `TryClaimCustomerAsync` clears tracking and checks the existing row | `MaxioSubscriptionService.TryClaimCustomerAsync`; key configured in `AppIdentityDbContext.OnModelCreating` |
| `Subscriptions.CreateSubscription` | `AppIdentityDbContext.MaxioSubscriptionClaims`, primary key `SubscriptionReference` (SHA-256-derived from user ID and plan handle) | A repeated request has the same deterministic reference, so its unique primary key rejects a second insert | `DbUpdateException`/in-memory key conflict; `TryClaimSubscriptionAsync` clears tracking and checks the existing user and handle | `MaxioSubscriptionService.TryClaimSubscriptionAsync`; key configured in `AppIdentityDbContext.OnModelCreating` |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
|---|---|---|---|
| `ProductFamilies.ListProductsForProductFamily` | 1,000 products; 200 per page with one lookahead page | `SubscriptionPlansResponse.IsTruncated` | `MaxioSubscriptionService.GetAvailablePlansAsync` |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
|---|---|---|---|---|
| `Customers.CreateCustomer` | `Customers.ReadCustomerByReference` | SHA-256-derived customer reference from the authenticated Identity user ID | `EnsureCustomerAsync` and `TryReconcileCustomerAsync` | `MaxioSubscriptionServiceTest.Subscribe_ReconcilesAcceptedWritesAndRepeatedRequestsDoNotDuplicate` accepts the customer, drops the create response, and verifies one create. |
| `Subscriptions.CreateSubscription` | `Subscriptions.FindSubscription` | SHA-256-derived subscription reference from authenticated user ID and selected product handle | `SubscribeAsync` and `TryReconcileSubscriptionAsync` | `MaxioSubscriptionServiceTest.Subscribe_ReconcilesAcceptedWritesAndRepeatedRequestsDoNotDuplicate` accepts the subscription, drops the create response, and verifies one create. |

## Assumptions & Blockers

- The SDK map has US/EU hosting but no sandbox environment member. The sandbox API key and site subdomain supplied to this run select the sandbox account on the SDK's Production server group.
- Local development uses `UseOnlyInMemoryDatabase=true`; identity-to-Maxio mappings survive within one process but are lost when it restarts. Production SQL Server retains the new identity-context tables through an EF migration.
- The installed plugin's generated SDK source is the required project reference and is outside the repository. Builds on another machine/CI runner require that plugin source to be installed and the project reference path to be updated.

