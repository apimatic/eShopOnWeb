# Maxio Advanced Billing integration plan

## 1. Scope & sequence
1. Read the configured family through ListProductsForProductFamily and validate a requested handle against the offered set.
2. Resolve an authenticated Identity user; claim customer creation, look up by reference, then CreateCustomer if absent.
3. Claim subscription creation and call CreateSubscription; reconcile uncertain outcomes with FindSubscription. Read account subscriptions through ListCustomerSubscriptions.
4. Add identity-store migration, endpoint error boundary, tests, sandbox verification and instructions.

## 2. CONTRACT SHEET
Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

| Controller · operation | Request and used body fields | Response / errors / paging | Source |
|---|---|---|---|
| ProductFamilies · ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | ProductFamilyId: string required, Page: int, PerPage: int; handle prefixed `handle:` | IReadOnlyList<ProductResponse> · Product: Product required; Product Handle, Name, PriceInCents, Interval, IntervalUnit, ArchivedAt; typed ListProductsForProductFamilyError TryGetString 404, TryGetRawError; page/per_page manual | sdk/dotnet/map/operations/ProductFamilies.md; Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs; Models/Product.cs |
| Customers · ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Reference: string required | CustomerResponse.Customer required; Customer.Id optional; RawError | sdk/dotnet/map/operations/Customers.md; Models/Customer.cs |
| Customers · CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Body: CreateCustomerRequest optional; Customer (`customer`): CreateCustomer required; FirstName (`first_name`), LastName (`last_name`), Email (`email`) required strings, Reference (`reference`) optional | CustomerResponse.Customer required; Id optional; CreateCustomerError TryGetCustomerErrorResponseModel 422, TryGetRawError; no real idempotency key | sdk/dotnet/map/operations/Customers.md; Models/CreateCustomer.cs |
| Customers · ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | CustomerId: int required | IReadOnlyList<SubscriptionResponse>; RawError; no paging parameters | sdk/dotnet/map/operations/Customers.md |
| Subscriptions · CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Body: CreateSubscriptionRequest optional; Subscription (`subscription`): CreateSubscription required; ProductHandle (`product_handle`), CustomerId (`customer_id`), Reference (`reference`) and PaymentCollectionMethod (`payment_collection_method`) optional but product and customer required by operation prose | SubscriptionResponse.Subscription optional; Subscription Id, State, Product, CurrentBillingAmountInCents, NextAssessmentAt, Currency, Reference; CreateSubscriptionError TryGetErrorListResponseModel 422, TryGetRawError; no real idempotency key | sdk/dotnet/map/operations/Subscriptions.md; Api/Subscriptions.cs; Models/CreateSubscription.cs; Models/Subscription.cs |
| Subscriptions · FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Reference: string optional, supplied | SubscriptionResponse.Subscription optional; FindSubscriptionError TryGetNoContent 404, TryGetRawError | sdk/dotnet/map/operations/Subscriptions.md |

CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
|---|---|---|
| Product handle accepted for enrollment belongs to configured family list | CreateSubscription ← ListProductsForProductFamily | enrollment before subscription claim and write |

Enum: CollectionMethod.Remittance serializes as `remittance` (current invoicing architecture; sdk/dotnet/src/MaxioAdvancedBilling/Models/Enums/CollectionMethod.cs). The sandbox returned a missing-payment-method validation error with automatic collection; enrollment chooses remittance so no card is required. IntervalUnit and SubscriptionState are open enums; the API returns their Value. Source sdk/dotnet/src/MaxioAdvancedBilling/Models/Enums/IntervalUnit.cs and SubscriptionState.cs.

Client: MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBillingClientOptions); BasicAuth username API key, password `x`; Production.Us.Site or Production.Us.BaseUrl override. ServerEnvironment Us/Eu; no sandbox enum. Source sdk/dotnet/sdk-map.md.

## 3. Trap notes
- Client and authentication setup has credential lifetime and server selection traps. MUST load maxio-advanced-billing:dotnet-client-initialization and maxio-advanced-billing:dotnet-authentication.
- Request envelopes and nullable generated models affect call acceptance. MUST load maxio-advanced-billing:dotnet-calling-endpoints and maxio-advanced-billing:dotnet-models.
- Exception variants and malformed responses can bypass typed error handlers. MUST load maxio-advanced-billing:dotnet-error-handling.
- Timeouts, retries, pagination, logging and ambiguous writes have separate semantics. MUST load maxio-advanced-billing:dotnet-configuration-resilience.
- Test through SDK HTTP seam. MUST load maxio-advanced-billing:dotnet-testing.

## 4. REQUIRED READING
- maxio-advanced-billing:dotnet-client-initialization · client
- maxio-advanced-billing:dotnet-authentication · credentials
- maxio-advanced-billing:dotnet-calling-endpoints · calls
- maxio-advanced-billing:dotnet-models · models
- maxio-advanced-billing:dotnet-error-handling · boundary
- maxio-advanced-billing:dotnet-configuration-resilience · resilience
- maxio-advanced-billing:dotnet-testing · tests

A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS
| Concern | Decision |
|---|---|
| Credential fail-fast | Bind Maxio configuration, require nonblank ApiKey, Subdomain or BaseUrl, and ProductFamilyHandle at startup. |
| Secret sourcing and rotation | User secrets/environment configuration; singleton client captured once; restart for rotation. |
| Total timeout | Disable retries; 15-second per-attempt timeout, 30-second HTTP request budget and up to 15 additional seconds for a reconciliation lookup following a provider error. |
| Write retry ownership | SDK retries disabled for both creates. |
| Idempotency and ambiguous writes | Neither operation has a real request idempotency key. Store claims before writes and reconcile by stable reference. |
| Observability | Log SDK request status and local trace identifier on failures; omit provider response bodies and secrets. The used error models declare no provider correlation identifier. |
| Sensitive data | Customer details are personal data; explicit LoggerFactory, bodies and headers off. |
| Environment selection | Only Production group is used: Us https://{site}.chargify.com, Eu https://{site}.ebilling.maxio.com; Ebb group Us/Eu https://events.chargify.com/{site} unused. No sandbox enum: sandbox site credentials and BaseUrl. |
| Duplicate prevention | Identity database primary-key claims before writes. In-memory mode loses claims on restart, as explicitly accepted in task. |
| Partial results | Cap products at 100 pages, return explicit incomplete indicator and reject subscription validation on incomplete results. |
| Unknown outcomes | Persist pending claim; look up references in the request catch, on later enrollment, and in BillingReconciler every 30 seconds. Never blindly resend while pending; typed validation rejection without action_link and with a successful not-found lookup releases the claim. |

DUPLICATE CLAIMS

| Write | Where claim stored | What rejects second | Catch | Where in code |
|---|---|---|---|---|
| CreateCustomer | Identity database | claim primary key | duplicate SaveChanges exception | SubscriptionService.Claim → SubscriptionService.EnsureCustomer |
| CreateSubscription | Identity database | claim primary key | duplicate SaveChanges exception | SubscriptionService.Claim → SubscriptionService.Subscribe |

PAGED READS

| Read | Cap | Caller indication | Where in code |
|---|---|---|---|
| ListProductsForProductFamily | 100 pages | incomplete boolean | SubscriptionService.Plans |

UNKNOWN OUTCOMES

| Write | Re-read | Reference | Where in code | Test |
|---|---|---|---|---|
| CreateCustomer | ReadCustomerByReference | stable user reference | SubscriptionService.EnsureCustomer catch and SubscriptionService.ReconcilePending | SubscriptionServiceTests.ReconcilesBothWritesWhenTheConnectionFailsAfterProviderAcceptsThem |
| CreateSubscription | FindSubscription | stable claim reference | SubscriptionService.Subscribe catch and SubscriptionService.ReconcilePending | SubscriptionServiceTests.ReconcilesBothWritesWhenTheConnectionFailsAfterProviderAcceptsThem and BackgroundReconciliationFindsAnInitiallyInvisibleWrite |

## 6. Assumptions & Blockers
In-memory mode is intentionally non-durable as the task states; production uses Identity SQL database and migration. A provider lookup that cannot find an uncertain write leaves the claim pending and blocks duplicate writes; the background worker periodically retries the reference lookup and later requests also reconcile. Customer names come from available Identity fields (only email/user name exists). SDK project reference points into the installed plugin and requires the same plugin on build machines.

## 7. Source labels
SDK sources above are relative to the plugin; uncertain timing and propagation of reference lookups are UNVERIFIED and are handled by retaining pending claims.

