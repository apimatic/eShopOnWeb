# Maxio Advanced Billing integration plan

## Scope & sequence
1. ListProductsForProductFamily for the configured family; expose selectable products.
2. ReadCustomerByReference, claim and CreateCustomer; FindSubscription, claim and CreateSubscription; expose ListCustomerSubscriptions.
3. Reconcile ambiguous writes by reference; use Identity database for durable claims and provider reads as truth.

## CONTRACT SHEET
Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

| Controller · method | Request and body | Response and error | Source |
|---|---|---|---|
| ProductFamilies.ListProductsForProductFamily(ListProductsForProductFamilyRequest, RequestOptions?, CancellationToken) | ProductFamilyId required string (handle: prefix supported), Page int, PerPage int | IReadOnlyList<ProductResponse>, Product (product): Product required; Id, Name, Handle, PriceInCents, Interval, IntervalUnit, ArchivedAt optional. Case A ListProductsForProductFamilyError TryGetString 404, fallback | sdk/dotnet/map/operations/ProductFamilies.md; Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs; Models/Product.cs |
| Customers.ReadCustomerByReference(ReadCustomerByReferenceRequest, RequestOptions?, CancellationToken) | Reference required string | CustomerResponse.Customer (customer) required; Id/reference optional. Case B RawError | sdk/dotnet/map/operations/Customers.md; Models/CustomerResponse.cs; Models/Customer.cs |
| Customers.CreateCustomer(CreateCustomerOperationRequest, RequestOptions?, CancellationToken) | Body optional CreateCustomerRequest; Customer (customer) required CreateCustomer; FirstName (first_name), LastName (last_name), Email (email) required string; Reference (reference) optional | CustomerResponse.Customer required. Case A CreateCustomerError TryGetCustomerErrorResponseModel 422, fallback; no request idempotency key | sdk/dotnet/map/operations/Customers.md; Models/CreateCustomer.cs |
| Subscriptions.FindSubscription(FindSubscriptionRequest, RequestOptions?, CancellationToken) | Reference optional string | SubscriptionResponse.Subscription (subscription) optional; Id, Reference, Customer, Product, State, ProductPriceInCents, Currency, NextAssessmentAt optional. Case A FindSubscriptionError TryGetNoContent 404, fallback | sdk/dotnet/map/operations/Subscriptions.md; Models/Subscription.cs |
| Subscriptions.CreateSubscription(CreateSubscriptionOperationRequest, RequestOptions?, CancellationToken) | Body optional CreateSubscriptionRequest; Subscription (subscription) required CreateSubscription; CustomerId (customer_id), ProductHandle (product_handle), Reference (reference), PaymentCollectionMethod (payment_collection_method) optional. Remittance enables invoice collection without a payment profile; other payment fields omitted | SubscriptionResponse.Subscription optional. Case A CreateSubscriptionError TryGetErrorListResponseModel 422, fallback; no request idempotency key | sdk/dotnet/map/operations/Subscriptions.md; Models/CreateSubscription.cs |
| Customers.ListCustomerSubscriptions(ListCustomerSubscriptionsRequest, RequestOptions?, CancellationToken) | CustomerId required int | IReadOnlyList<SubscriptionResponse>; Case B RawError; no paging inputs | sdk/dotnet/map/operations/Customers.md; Requests/Customers/ListCustomerSubscriptionsRequest.cs |

### CROSS-OPERATION INVARIANTS
| Invariant | Operations | Enforced where |
|---|---|---|
| Product handle must be among configured family products | CreateSubscription ← ListProductsForProductFamily | Before claim and CreateSubscription |
| Customer ID belongs to caller | CreateSubscription ← ReadCustomerByReference/CreateCustomer | Before CreateSubscription |

Enums: CollectionMethod `remittance`; IntervalUnit `day`, `month`; SubscriptionState is open and its Value is passed through. Client: BasicAuth username API key/password x, regional server site configured, optional Production.Us.BaseUrl override; map server groups Production and Ebb with Us and Eu, scope uses Production only; no sandbox enum, credentials and subdomain select sandbox.

## Trap notes
- Client lifetime, authentication and URL override affect deployment and safety. MUST load maxio-advanced-billing:dotnet-client-initialization, maxio-advanced-billing:dotnet-authentication, maxio-advanced-billing:dotnet-configuration-resilience.
- Request envelopes and open enum handling affect serialization. MUST load maxio-advanced-billing:dotnet-calling-endpoints, maxio-advanced-billing:dotnet-models.
- Failures after a write may be ambiguous. MUST load maxio-advanced-billing:dotnet-error-handling, maxio-advanced-billing:dotnet-testing.

## REQUIRED READING
- maxio-advanced-billing:dotnet-client-initialization · client
- maxio-advanced-billing:dotnet-authentication · credentials
- maxio-advanced-billing:dotnet-calling-endpoints · calls
- maxio-advanced-billing:dotnet-models · models
- maxio-advanced-billing:dotnet-error-handling · boundary
- maxio-advanced-billing:dotnet-configuration-resilience · resilience
- maxio-advanced-billing:dotnet-testing · tests

A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## PRODUCTION READINESS
| Concern | Decision |
|---|---|
| Credentials | IConfiguration Maxio section, startup validate API key, subdomain and family; user-secrets for development. |
| Rotation | Singleton captures settings once; restart to rotate. |
| Timeout | 5 seconds per attempt, one read retry; total boundary token limits SDK calls to 15 seconds. |
| Retry | Reads one retry; writes per-call MaxRetries=0. |
| Idempotency | No caller-supplied SDK key; claim before writes and reconcile via deterministic references. |
| Observability | Provider status and sanitized errors logged; no request bodies or secrets. |
| Sensitive data | Customer email and names; explicit logger factory, body logging off; no form bodies used. |
| Environment | Production.Us configured by Maxio:Subdomain or literal Maxio:BaseUrl; sandbox determined by supplied site credentials. Ebb unused. |
| Concurrency | Identity database primary-key claims, scoped to the configured billing site, serialize each customer and each user/plan write. |
| Partial results | Product pages capped and report truncation; customer subscription operation has no pagination controls. |
| Unknown outcomes | Retain claims and reconcile deterministic references on later calls when immediate reconciliation cannot complete. |
| Missing local records | Look up customer and subscription by reference at provider. |

### DUPLICATE CLAIMS
| Write | Where claim stored | Rejection | Catch | Where in code |
|---|---|---|---|---|
| CreateCustomer | Identity DB primary key | duplicate primary key | Claim catches DbUpdateException or in-memory ArgumentException | SubscriptionService.Claim → SubscriptionService.EnsureCustomer |
| CreateSubscription | Identity DB primary key | duplicate primary key | Claim catches DbUpdateException or in-memory ArgumentException | SubscriptionService.Claim → SubscriptionService.Subscribe |

### PAGED READS
| Read | Cap | Disclosure | Where in code |
|---|---|---|---|
| ListProductsForProductFamily | 10 pages of 200 | truncated field; refuse write on truncated catalog | SubscriptionService.Plans |

### UNKNOWN OUTCOMES
| Write | Re-read | Reference | Where in code | Test |
|---|---|---|---|---|
| CreateCustomer | ReadCustomerByReference | deterministic user ID reference | SubscriptionService.EnsureCustomer catch and subsequent EnsureCustomer/Mine | SubscriptionRecoveryTests.LostResponsesAreReconciledWithoutRepeatingWrites and DelayedCustomerVisibilityKeepsClaimAndReconcilesOnNextRequest |
| CreateSubscription | FindSubscription | deterministic user ID and plan reference | SubscriptionService.Subscribe catch and subsequent Subscribe | SubscriptionRecoveryTests.LostResponsesAreReconciledWithoutRepeatingWrites |

## Assumptions & Blockers
One subscription per user and product is the idempotency scope. An unresolved write remains blocked until reconciliation confirms provider state or an operator investigates; a 404 is not proof the original write cannot still complete. In-memory storage loses claims on restart; production requires the existing SQL Identity database and migration. Customer subscription list has no SDK paging parameters, so completeness depends on provider behavior (UNVERIFIED).
