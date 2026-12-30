# Maxio Advanced Billing plan

## 1. Scope & sequence

1. Bind and validate PublicApi configuration and register the SDK client.
2. Browse via ListProductsForProductFamily. Reuse this catalog before enrollment.
3. Resolve JWT user ID through Identity with username fallback for older tokens. ReadCustomerByReference, then CreateCustomer on enrollment if absent.
4. ListCustomerSubscriptions for account, replay and recovery. CreateSubscription for a new plan only.
5. Exercise authenticated HTTP, concurrency, refusal, connection loss and sandbox replay.

| Convention | Exemplar |
|---|---|
| JWT and route mapping | src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs |
| Token name | src/Infrastructure/Identity/IdentityTokenClaimService.cs |
| EF Identity storage | src/Infrastructure/Identity/AppIdentityDbContext.cs |
| API tests | tests/PublicApiIntegrationTests/ProgramTest.cs |

## 2. CONTRACT SHEET

Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Namespace key under MaxioAdvancedBilling — M = Models, E = Models.Enums, R = Requests, X = Errors, B = Core.ErrorResponse.RawError, RequestOptions in Core (Core/RequestOptions.cs). ? means optional, ! required. All operations use BasicAuth. Each source is relative to sdk/dotnet with corresponding records in src/MaxioAdvancedBilling, one file per type.

| Controller | Method | Request | Body | Response | Error | Pages | Source |
|---|---|---|---|---|---|---|---|
| ProductFamilies | ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | R.ProductFamilies.ListProductsForProductFamilyRequest ProductFamilyId string! (handle: prefix), Page int=1, PerPage int=20 max 200, IncludeArchived bool? | — | IReadOnlyList<M.ProductResponse> Product(product) M.Product! | A X.ListProductsForProductFamilyError TryGetString 404 string, TryGetRawError B | manual page, per_page | map/operations/ProductFamilies.md, Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs |
| Customers | ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | R.Customers.ReadCustomerByReferenceRequest Reference string! | — | M.CustomerResponse Customer(customer) M.Customer! | B raw | — | map/operations/Customers.md |
| Customers | CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | R.Customers.CreateCustomerOperationRequest Body M.CreateCustomerRequest? | Customer(customer) M.CreateCustomer! FirstName(first_name), LastName(last_name), Email(email) string!, Reference(reference) string? unique. Omit address, state and country | M.CustomerResponse as above | A X.CreateCustomerError TryGetCustomerErrorResponseModel 422 M.CustomerErrorResponseModel, TryGetRawError B | — | map/operations/Customers.md, Api/Customers.cs, Models/CreateCustomer.cs |
| Customers | ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | R.Customers.ListCustomerSubscriptionsRequest CustomerId int! | — | IReadOnlyList<M.SubscriptionResponse> Subscription(subscription) M.Subscription? | B raw | all | map/operations/Customers.md, Api/Customers.cs |
| Subscriptions | CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | R.Subscriptions.CreateSubscriptionOperationRequest Body M.CreateSubscriptionRequest? | Subscription(subscription) M.CreateSubscription! ProductHandle(product_handle) string?, CustomerId(customer_id) int?, Reference(reference) string?, PaymentCollectionMethod(payment_collection_method) E.CollectionMethod?. Supply handle + existing customer, omit numeric product, alternate customer fields, price points, components and payment profile | M.SubscriptionResponse as above | A X.CreateSubscriptionError TryGetErrorListResponseModel 422 M.ErrorListResponseModel, TryGetRawError B | — | map/operations/Subscriptions.md, Api/Subscriptions.cs, Models/CreateSubscription.cs |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
|---|---|---|
| Product handle must be offered by the configured family | CreateSubscription ← ListProductsForProductFamily | SubscriptionService.SubscribeAsync before either write |
| Customer ID belongs to this account | CreateSubscription ← ReadCustomerByReference or CreateCustomer | SubscriptionService.SubscribeAsync before enrollment |

| Shape | Inner members | Source |
|---|---|---|
| M.Product | Handle(handle), Name(name) string?, PriceInCents(price_in_cents) long?, Interval(interval) int?, IntervalUnit(interval_unit) E.IntervalUnit?, ArchivedAt(archived_at) DateTimeOffset?, ProductFamily(product_family) M.ProductFamily? with Handle(handle) string?, ArchivedAt(archived_at) DateTimeOffset? | Models/Product.cs, Models/ProductFamily.cs |
| M.Customer | Id(id) int?, Reference(reference) string? | Models/Customer.cs |
| M.Subscription | Id(id) int?, Reference(reference), Currency(currency) string?, Customer(customer) M.Customer?, Product(product) M.Product?, NextAssessmentAt(next_assessment_at) DateTimeOffset?, State(state) E.SubscriptionState? | Models/Subscription.cs |
| E.IntervalUnit | Day/day, Month/month | Models/Enums/IntervalUnit.cs |
| E.SubscriptionState | Preserve wire values including unknown. Pending/pending, FailedToCreate/failed_to_create, Trialing/trialing, Assessing/assessing, Active/active, SoftFailure/soft_failure, PastDue/past_due, Suspended/suspended, Canceled/canceled, Expired/expired, Paused/paused, Unpaid/unpaid, TrialEnded/trial_ended, OnHold/on_hold, AwaitingSignup/awaiting_signup | Models/Enums/SubscriptionState.cs |
| E.CollectionMethod | Remittance/remittance, Automatic/automatic, Invoice/invoice, Prepaid/prepaid | Models/Enums/CollectionMethod.cs |
| Client | MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient httpClient, MaxioAdvancedBillingClientOptions options), Core.Authentication.Basic.BasicAuthCredentials username from Maxio:ApiKey, password x. Server.Production.Us.Site from Maxio:Subdomain or BaseUrl from Maxio:BaseUrl | sdk-map.md |

## 3. Trap notes

- Step 1, client ownership affects connection reuse. MUST load maxio-advanced-billing:dotnet-client-initialization
- Step 1, credential precedence risks using the wrong account. MUST load maxio-advanced-billing:dotnet-authentication
- Steps 1–4, timeout scope and automatic retries affect duplicate billing. MUST load maxio-advanced-billing:dotnet-configuration-resilience
- Steps 2–4, request wrappers affect serialization. MUST load maxio-advanced-billing:dotnet-calling-endpoints
- Steps 2–4, open enums and absent fields can distort state. MUST load maxio-advanced-billing:dotnet-models
- Steps 2–4, malformed success can conceal a committed write. MUST load maxio-advanced-billing:dotnet-error-handling
- Step 5, incorrect HTTP doubles can hide transport failures. MUST load maxio-advanced-billing:dotnet-testing

## 4. REQUIRED READING

- maxio-advanced-billing:dotnet-getting-started — all steps
- maxio-advanced-billing:dotnet-client-initialization — 1
- maxio-advanced-billing:dotnet-authentication — 1
- maxio-advanced-billing:dotnet-configuration-resilience — 1–4
- maxio-advanced-billing:dotnet-calling-endpoints — 2–4
- maxio-advanced-billing:dotnet-models — 2–4
- maxio-advanced-billing:dotnet-error-handling — 2–4
- maxio-advanced-billing:dotnet-testing — 5

a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Decision |
|---|---|
| 1 | Validate Maxio section on start. Require nonblank key and family plus valid subdomain unless an absolute override is supplied. |
| 2 | Development user secrets, deployment configuration. Singleton options captured at first resolution, restart on rotation. |
| 3 | 30 s linked cancellation deadline for billing work, 6 s per attempt. |
| 4 | GET one retry, each POST MaxRetries = 0. |
| 5 | Neither write has a caller idempotency key. Use unique customer reference and stable per-user plan reference for reconciliation. |
| 6 | Information on creation, warning on provider failure with trace ID and status. Neither declared error body specifies a correlation ID. |
| 7 | PII in JSON. Set LoggerFactory explicitly, LogRequestBody off, no form fields, never log payloads. |
| 8 | Production group only. Us https://{site}.chargify.com, Eu https://{site}.ebilling.maxio.com, Ebb both https://events.chargify.com/{site} unused. No sandbox enum. Use sandbox site/key for development, explicit override for other hosting, isolated test handler. |
| 9 | Identity database primary key claims below, released on definitive refusal. |
| 10 | Reject truncated catalog as unavailable. |
| 11 | Immediately reconcile ambiguous writes, keep unresolved claims pending, later requests consult provider before writing. |
| 12 | Always resolve customer by reference and list their subscriptions, even without local records. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
|---|---|---|---|---|
| CreateCustomer | Identity DB billing claim per site and user | PK | claim insert catches duplicate SQL DbUpdateException or in-memory ArgumentException | BillingWrites.TryClaimAsync → SubscriptionService.CreateCustomerAsync |
| CreateSubscription | Identity DB billing claim per site, user and handle | PK | claim insert catches duplicate SQL DbUpdateException or in-memory ArgumentException | BillingWrites.TryClaimAsync → SubscriptionService.CreateSubscriptionAsync |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
|---|---|---|---|
| ListProductsForProductFamily | 100 pages | 502 ProblemDetails instead of a partial list | SubscriptionService.PlansAsync → BillingEndpoint.ExecuteAsync |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
|---|---|---|---|---|
| CreateCustomer | ReadCustomerByReference | Identity ID based reference | BillingWrites.EnsureAsync catch → SubscriptionService.FindCustomerAsync | SubscriptionTests.LostResponsesAreReconciledAndAccountReadsAreLiveAndIsolated |
| CreateSubscription | ListCustomerSubscriptions | verified customer and plan reference | BillingWrites.EnsureAsync catch → SubscriptionService.ListAsync | SubscriptionTests.LostResponsesAreReconciledAndAccountReadsAreLiveAndIsolated |

## 6. Assumptions & Blockers

- SubscriptionService.SubscribeAsync reuses an existing enrollment per user and plan regardless of state. CreateCustomerAsync supplies eShop Shopper for the required name fields because Identity only stores username and email.
- FindCustomerAsync treats only an explicit customer lookup 404 as absent. ToSubscription validates ownership, product and state. The sandbox confirmed cardless remittance, with a transient pending state followed by active and a billing date.
- No planning blockers.

## 7. Source labels

Paths above are relative to the plugin SDK root or its src/MaxioAdvancedBilling directory. UNVERIFIED identifies wire behavior to guard during execution.
