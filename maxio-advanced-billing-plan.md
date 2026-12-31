# Maxio Advanced Billing implementation plan

## Scope & sequence

| Step | Work | Repository pattern |
|---|---|---|
| 1 | Bind and validate options, register SDK, verify sandbox with ReadSite during live verification | DI in src/PublicApi/Program.cs |
| 2 | JWT plan browsing via ListProducts | Ardalis actions in src/PublicApi/AuthEndpoints/AuthenticateEndpoint.cs |
| 3 | Resolve Identity user, ReadCustomerByReference, claim and CreateCustomer if absent | Identity in src/Infrastructure/Identity/AppIdentityDbContext.cs |
| 4 | ListCustomerSubscriptions, claim and CreateSubscription if absent, re-read on uncertainty | JWT in src/Infrastructure/Identity/IdentityTokenClaimService.cs |
| 5 | Account via ReadCustomerByReference and ListCustomerSubscriptions, test and verify | host in tests/PublicApiIntegrationTests/ProgramTest.cs |

## CONTRACT SHEET

Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Namespace key for compact signatures below (sdk/dotnet/sdk-map.md). C = MaxioAdvancedBilling.Core, M = MaxioAdvancedBilling.Models, R = MaxioAdvancedBilling.Requests, E = MaxioAdvancedBilling.Errors. Methods return Task of the envelope. B = C.Exceptions.ApiException<C.ErrorResponse.RawError> (StatusCode, ReadAsBytes, ReadAsString, ReadAsJson<T>). A = C.Exceptions.ApiException of the stated E type, also TryGetRawError(out C.ErrorResponse.RawError?) fallback. ! means required. Source links are relative to sdk/dotnet/map/operations, with each type's matching source under src/MaxioAdvancedBilling.

| Controller | Method | Request members used | Body | Envelope and fields read | Error | Pages | Source |
|---|---|---|---|---|---|---|---|
| Sites | ReadSite(C.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | none | none | M.SiteResponse.Site(site) M.Site! Test(test) bool? | B | none | Sites.md, Models/Site.cs |
| Products | ListProducts(R.Products.ListProductsRequest request, C.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Page int=1, PerPage int=20 max 200, IncludeArchived bool? | none | IReadOnlyList<M.ProductResponse>, Product(product) M.Product! below | B | manual page | Products.md, Requests/Products/ListProductsRequest.cs |
| Customers | ReadCustomerByReference(R.Customers.ReadCustomerByReferenceRequest request, C.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Reference string! | none | M.CustomerResponse.Customer(customer) M.Customer! Id(id) int?, Reference(reference) string? | B | none | Customers.md, Models/Customer.cs |
| Customers | CreateCustomer(R.Customers.CreateCustomerOperationRequest request, C.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Body M.CreateCustomerRequest? | Customer(customer) M.CreateCustomer! FirstName(first_name), LastName(last_name), Email(email) string!, Reference(reference) string? unique. Omit address, tax IDs, locale | M.CustomerResponse as above | A E.CreateCustomerError 422 TryGetCustomerErrorResponseModel(out M.CustomerErrorResponseModel?) | none | Customers.md, Api/Customers.cs, Models/CreateCustomer.cs |
| Customers | ListCustomerSubscriptions(R.Customers.ListCustomerSubscriptionsRequest request, C.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | CustomerId int! | none | IReadOnlyList<M.SubscriptionResponse> below | B | all | Customers.md, Api/Customers.cs |
| Subscriptions | CreateSubscription(R.Subscriptions.CreateSubscriptionOperationRequest request, C.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Body M.CreateSubscriptionRequest? | Subscription(subscription) M.CreateSubscription! ProductHandle(product_handle) string?, CustomerId(customer_id) int?, Reference(reference) string?, PaymentCollectionMethod(payment_collection_method) M.Enums.CollectionMethod? set Remittance/remittance (Models/Enums/CollectionMethod.cs). Existing customer and product by handle, omit alternative selectors, components, payment profile and custom pricing | M.SubscriptionResponse below | A E.CreateSubscriptionError 422 TryGetErrorListResponseModel(out M.ErrorListResponseModel?) | none | Subscriptions.md, Api/Subscriptions.cs, Models/CreateSubscription.cs |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
|---|---|---|
| Exact plan handle in available configured family, unarchived and no required card | CreateSubscription ← ListProducts | SubscriptionService.SubscribeAsync before either write |
| Customer belongs to JWT user | CreateSubscription and ListCustomerSubscriptions ← ReadCustomerByReference or CreateCustomer | customer reference and ID verification in billing client |

| Field group | Members | Source |
|---|---|---|
| M.Product | Name(name), Handle(handle) string?, PriceInCents(price_in_cents) long?, Interval(interval) int?, IntervalUnit(interval_unit) M.Enums.IntervalUnit?, ArchivedAt(archived_at) DateTimeOffset?, RequireCreditCard(require_credit_card) bool?, ProductFamily(product_family) M.ProductFamily? Handle(handle) string?, ArchivedAt(archived_at) DateTimeOffset? | Models/Product.cs, Models/ProductFamily.cs |
| M.SubscriptionResponse.Subscription(subscription) M.Subscription? | Id(id) int?, Customer(customer) M.Customer?, Product(product) M.Product?, Reference(reference), Currency(currency) string?, State(state) M.Enums.SubscriptionState?, NextAssessmentAt(next_assessment_at) DateTimeOffset? | Models/SubscriptionResponse.cs, Models/Subscription.cs |
| M.Enums.IntervalUnit | Day/day, Month/month | Models/Enums/IntervalUnit.cs |
| M.Enums.SubscriptionState | Pending/pending, FailedToCreate/failed_to_create, Trialing/trialing, Assessing/assessing, Active/active, SoftFailure/soft_failure, PastDue/past_due, Suspended/suspended, Canceled/canceled, Expired/expired, Paused/paused, Unpaid/unpaid, TrialEnded/trial_ended, OnHold/on_hold, AwaitingSignup/awaiting_signup. Preserve open values | Models/Enums/SubscriptionState.cs |
| Client | MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions), BasicAuth C.Authentication.Basic.BasicAuthCredentials Username = Maxio:ApiKey, Password = x. Server.Production.Us.Site defaults to subdomain placeholder, explicit BaseUrl overrides it | sdk-map.md, ServiceCollectionExtensions.cs |
| Missing customer | Sandbox verified. Use only lookup 404 as absence, guard missing or mismatched fields and fail closed on other responses | Customers.md and sandbox verification |

## Trap notes

- 1 SDK availability affects reproducibility. MUST load dotnet-getting-started
- 1 Client lifetime affects connection reuse. MUST load dotnet-client-initialization
- 1 Credential fallback may select the wrong key. MUST load dotnet-authentication
- 1–5 Timeouts and retries may magnify outages and duplicate writes. MUST load dotnet-configuration-resilience
- 2–5 Result and paging semantics may hide errors. MUST load dotnet-calling-endpoints
- 2–5 Missing nested data and unknown enum values can break rendering. MUST load dotnet-models
- 2–5 Response drift can expose internal exceptions. MUST load dotnet-error-handling
- 5 Stubbing at the wrong layer can bypass serialization. MUST load dotnet-testing

## REQUIRED READING

- maxio-advanced-billing:dotnet-getting-started · project reference
- maxio-advanced-billing:dotnet-client-initialization · client
- maxio-advanced-billing:dotnet-authentication · credentials
- maxio-advanced-billing:dotnet-configuration-resilience · budgets and retries
- maxio-advanced-billing:dotnet-calling-endpoints · calls
- maxio-advanced-billing:dotnet-models · DTOs
- maxio-advanced-billing:dotnet-error-handling · boundary
- maxio-advanced-billing:dotnet-testing · transport tests

a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## PRODUCTION READINESS

| # | Decision |
|---|---|
| 1 | Validate Maxio:ApiKey, Maxio:Subdomain and Maxio:ProductFamilyHandle at startup, optional absolute Maxio:BaseUrl. Fixed Basic password. |
| 2 | IConfiguration, user-secrets for development, singleton constructed on first resolution. Restart to rotate. |
| 3 | 30 s linked action deadline including reconciliation, 10 s per attempt. |
| 4 | One read retry. Per-write MaxRetries = 0. |
| 5 | Neither create has an idempotency key. Claim first and reconcile via references. |
| 6 | Warning on upstream failures with operation/status and local trace ID, error on unresolved writes. Neither declared error model exposes a correlation ID. |
| 7 | Personal data in JSON. Explicit null logger factory, bodies off, no form keys. No raw exceptions or payloads in logs or responses. |
| 8 | MaxioAdvancedBilling.Servers.ServerEnvironment Us default, Eu alternative. Production Us https://{site}.chargify.com, Eu https://{site}.ebilling.maxio.com. Ebb both https://events.chargify.com/{site} unused. Only Production Us with configured sandbox site/key or explicit BaseUrl. No sandbox enum. Verify Test before live exercise. |
| 9 | SQL Identity primary key with EF in-memory equivalent in development. |
| 10 | Fail closed on capped catalog. |
| 11 | Re-read on uncertain writes. Keep unresolved claims pending and reconcile on future provider reads. |
| 12 | Always lookup by user reference, then list by customer ID regardless of local records. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
|---|---|---|---|---|
| CreateCustomer | AppIdentityDbContext per site and user | primary key | claim insertion catches SQL duplicate DbUpdateException or in-memory ArgumentException | SubscriptionService.TryClaimAsync → MaxioBilling.CreateCustomerAsync |
| CreateSubscription | AppIdentityDbContext per site, user and plan | primary key | claim insertion catches SQL duplicate DbUpdateException or in-memory ArgumentException | SubscriptionService.TryClaimAsync → MaxioBilling.CreateSubscriptionAsync |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
|---|---|---|---|
| ListProducts | 50 pages of 200 | 502 ProblemDetails, no partial list | MaxioBilling.ListPlansAsync → BillingRequest.ExecuteAsync |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
|---|---|---|---|---|
| CreateCustomer | ReadCustomerByReference | Identity user reference | SubscriptionService.EnsureAsync catch → MaxioBilling.FindCustomerAsync | ReconcilesBothLostResponsesAndReadsLiveStateWithoutLocalRows |
| CreateSubscription | ListCustomerSubscriptions | verified customer ID and exact plan handle | SubscriptionService.EnsureAsync catch → MaxioBilling.ListSubscriptionsAsync | ReconcilesBothLostResponsesAndReadsLiveStateWithoutLocalRows |

## Assumptions & Blockers

- MaxioBilling.CreateCustomerAsync uses the neutral name eShop Shopper because the Identity profile has no personal name fields.
- SubscriptionService.SubscribeAsync requires an explicit handle and returns the current enrollment on replay, including terminal states. MaxioBilling.CreateSubscriptionAsync selects remittance because the sandbox rejected automatic collection without a payment method.
- No planning blockers. In-memory records last one run.
