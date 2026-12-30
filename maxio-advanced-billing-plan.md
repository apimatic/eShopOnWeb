# Maxio Advanced Billing integration

## 1. Scope & sequence

1. Register the plugin SDK in PublicApi. Use the existing bearer policy and Identity lookup.
2. ListProductsForProductFamily supplies both browsing and selection validation.
3. ReadCustomerByReference, then CreateCustomer if missing. ListCustomerSubscriptions, then CreateSubscription if missing. Reuse the reads for account and recovery.
4. Test via the SDK transport and verify with a sandbox JWT flow.

| Pattern | Exemplar |
|---|---|
| Minimal API endpoint with bearer scheme | src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs |
| Token name | src/Infrastructure/Identity/IdentityTokenClaimService.cs |
| Identity persistence | src/Infrastructure/Identity/AppIdentityDbContext.cs |
| HTTP test host | tests/PublicApiIntegrationTests/ProgramTest.cs |

## 2. CONTRACT SHEET

Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.

Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Notation below uses M = MaxioAdvancedBilling.Models, E = MaxioAdvancedBilling.Errors, R = MaxioAdvancedBilling.Requests, RequestOptions = MaxioAdvancedBilling.Core.RequestOptions. All rows return Task of the envelope. Required fields marked !. A includes TryGetRawError, B is MaxioAdvancedBilling.Core.ErrorResponse.RawError.

|Controller and signature|Request members|Body|Envelope|Error|Paging|Source|
|---|---|---|---|---|---|---|
|ProductFamilies.ListProductsForProductFamily(R.ProductFamilies.ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)|ProductFamilyId string! with handle: prefix, Page int default 1, PerPage int default 20 max 200, IncludeArchived bool?|none|IReadOnlyList<M.ProductResponse> with Product(product) M.Product!|A E.ListProductsForProductFamilyError.TryGetString 404 string|manual|map/operations/ProductFamilies.md, Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs|
|Customers.ReadCustomerByReference(R.Customers.ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)|Reference string!|none|M.CustomerResponse.Customer(customer) M.Customer!|B|none|map/operations/Customers.md|
|Customers.CreateCustomer(R.Customers.CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)|Body M.CreateCustomerRequest?|Customer(customer) M.CreateCustomer! FirstName(first_name), LastName(last_name), Email(email) string!, Reference(reference) unique string?. Omit address, locale and tax identifiers|M.CustomerResponse as above|A E.CreateCustomerError.TryGetCustomerErrorResponseModel 422 M.CustomerErrorResponseModel|none|map/operations/Customers.md, Api/Customers.cs, Models/CreateCustomer.cs|
|Customers.ListCustomerSubscriptions(R.Customers.ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)|CustomerId int!|none|IReadOnlyList<M.SubscriptionResponse> with Subscription(subscription) M.Subscription?|B|none|map/operations/Customers.md, Api/Customers.cs|
|Subscriptions.CreateSubscription(R.Subscriptions.CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)|Body M.CreateSubscriptionRequest?|Subscription(subscription) M.CreateSubscription! ProductHandle(product_handle) string?, CustomerId(customer_id) int?, Reference(reference) string?. Supply both product and customer, omit alternate IDs, pricing overrides, payment profile and components|M.SubscriptionResponse as above|A E.CreateSubscriptionError.TryGetErrorListResponseModel 422 M.ErrorListResponseModel|none|map/operations/Subscriptions.md, Api/Subscriptions.cs, Models/CreateSubscription.cs|

### CROSS-OPERATION INVARIANTS

|Invariant|Operations|Enforced where|
|---|---|---|
|Product handle exactly matches an offered cardless, unarchived plan in the configured family|CreateSubscription ← ListProductsForProductFamily|SubscriptionService.SubscribeAsync before any write|
|Customer id belongs to the authenticated user reference|CreateSubscription ← ReadCustomerByReference or CreateCustomer|SubscriptionService.SubscribeAsync before enrollment|

|Type|Fields read or values|Source|
|---|---|---|
|M.Product|Handle(handle), Name(name) string?, PriceInCents(price_in_cents) long?, Interval(interval) int?, IntervalUnit(interval_unit) M.Enums.IntervalUnit?, ArchivedAt(archived_at) DateTimeOffset?, RequireCreditCard(require_credit_card) bool?, ProductFamily(product_family) M.ProductFamily? with Handle(handle) string?, ArchivedAt(archived_at) DateTimeOffset?|Models/Product.cs, Models/ProductFamily.cs|
|M.Customer|Id(id) int?, Reference(reference) string?|Models/Customer.cs|
|M.Subscription|Id(id) int?, State(state) M.Enums.SubscriptionState?, NextAssessmentAt(next_assessment_at) DateTimeOffset?, Currency(currency), Reference(reference) string?, ProductPriceInCents(product_price_in_cents) long?, Customer(customer) M.Customer?, Product(product) M.Product? can be null on component-only subscriptions|Models/Subscription.cs|
|M.Enums.IntervalUnit, M.Enums.SubscriptionState|Open strings, preserve Value. Interval units day, month. Pending (pending) is transient and can disappear on rejection, so re-read before confirming.|Models/Enums/IntervalUnit.cs, Models/Enums/SubscriptionState.cs|
|M.CreateSubscription.PaymentCollectionMethod(payment_collection_method) M.Enums.CollectionMethod?|Remittance (remittance) for cardless invoicing. Other members Automatic (automatic), Prepaid (prepaid), Invoice (invoice, legacy).|Models/CreateSubscription.cs, Models/Enums/CollectionMethod.cs|
|MaxioAdvancedBilling.MaxioAdvancedBillingClient|HttpClient + MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions. BasicAuth MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials Username = Maxio:ApiKey, Password = x. Server.Production.Us.Site replaces default subdomain, BaseUrl overrides template.|sdk-map.md|

## 3. Trap notes

- 1 Client lifetime affects connection reuse. MUST load dotnet-client-initialization
- 1 Missing credential parts can break first calls. MUST load dotnet-authentication
- 1 Retry and body logging defaults can duplicate writes or leak PII. MUST load dotnet-configuration-resilience
- 2 Request wrapping affects binding. MUST load dotnet-calling-endpoints
- 2 Open enum handling can lose new states. MUST load dotnet-models
- 3 Schema drift can hide a successful enrollment. MUST load dotnet-error-handling
- 4 Incomplete stubs can bypass serialization. MUST load dotnet-testing

## 4. REQUIRED READING

- maxio-advanced-billing:dotnet-getting-started — all contracts
- maxio-advanced-billing:dotnet-client-initialization — 1
- maxio-advanced-billing:dotnet-authentication — 1
- maxio-advanced-billing:dotnet-configuration-resilience — 1–3
- maxio-advanced-billing:dotnet-calling-endpoints — 2–3
- maxio-advanced-billing:dotnet-models — 2–3
- maxio-advanced-billing:dotnet-error-handling — 3
- maxio-advanced-billing:dotnet-testing — 4

a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

|#|Concern|Decision|
|---|---|---|
|1|Credentials|Validate Maxio section at startup. Require nonblank key, family and site unless a valid base replaces site. SDK Basic password fixed by protocol.|
|2|Rotation|Development user secrets, deployment configuration. Singleton captures options on first use. Restart on rotation.|
|3|Budget|30 seconds per handler by linked token including reconciliation. Five seconds per attempt.|
|4|Retry|One retry for reads, RequestOptions.MaxRetries = 0 for each write.|
|5|Idempotency|Neither request has a caller key. Store claims and reconcile by customer reference and customer's plan.|
|6|Observability|Warnings for provider failures with type, status and local trace. No documented correlation ID in these error bodies.|
|7|Sensitive data|Explicit NullLoggerFactory, LogRequestBody off, disable HTTP client URL logging. JSON only, no form keys.|
|8|Environment|Production group Us https://{site}.chargify.com, Eu https://{site}.ebilling.maxio.com. Ebb both https://events.chargify.com/{site} unused. No sandbox enum. Use Us with test site credentials here, deployment-specific site or verbatim Maxio:BaseUrl elsewhere.|
|9|Concurrency|Identity database claims below. In-memory durability limited to process lifetime.|
|10|Partial results|Report truncated plan lists explicitly.|
|11|Unknown outcomes|Re-read before returning. Retain unresolved claim to prevent replay, reconcile on subsequent lookups.|
|12|Missing records|Always read by user reference then list from Maxio even without local records.|

### DUPLICATE CLAIMS

|Write|Where the claim is stored|What rejects the second one|Where that rejection is caught|Where in the code|
|---|---|---|---|---|
|CreateCustomer|Identity DB per site and user|Primary key|Claim insert catches SQL duplicate or in-memory ArgumentException|BillingWrites.TryClaimAsync → MaxioBilling.CreateCustomerAsync|
|CreateSubscription|Identity DB per site, user and plan|Primary key|Claim insert catches SQL duplicate or in-memory ArgumentException|BillingWrites.TryClaimAsync → MaxioBilling.CreateSubscriptionAsync|

### PAGED READS

|Read|What caps it|How the caller learns the answer was cut short|Where in the code|
|---|---|---|---|
|ListProductsForProductFamily|25 pages of 200|IsTruncated, refuse unverified selections|MaxioBilling.ListPlansAsync|

### UNKNOWN OUTCOMES

|Write|The operation you re-read with|The reference you search by|Where in the code|The test that fails the connection|
|---|---|---|---|---|
|CreateCustomer|ReadCustomerByReference|stable Identity user reference|BillingWrites.EnsureAsync catch, ReconcileAsync sweep|SubscriptionsTests.LostResponseIsReconciledWithoutResending(customer)|
|CreateSubscription|ListCustomerSubscriptions|verified customer and plan handle|BillingWrites.EnsureAsync catch, ReconcileAsync sweep|SubscriptionsTests.LostResponseIsReconciledWithoutResending(subscription)|

## 6. Assumptions & Blockers

- One enrollment per user and plan. Lifecycle changes are outside scope. Identity lacks personal names, so use neutral customer labels and the account email.
- Verified in sandbox — treat only customer lookup HTTP 404 as absent. Reject incomplete or inconsistent provider results.
- No planning blockers. Baseline tests pass with the inherited host URLs cleared.

## 7. Source labels

Map paths are relative to the plugin's sdk/dotnet. C# paths start at src/MaxioAdvancedBilling there. UNVERIFIED denotes a defensive runtime check.
