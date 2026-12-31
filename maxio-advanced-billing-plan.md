# Maxio Advanced Billing integration

## 1. Scope & sequence

1. Register the plugin SDK with PublicApi and configure JWT endpoints using the Ardalis pattern in src/PublicApi/AuthEndpoints/AuthenticateEndpoint.cs.
2. Browse and validate via ListProductsForProductFamily. Resolve the token name against Identity as in src/Infrastructure/Identity/IdentityTokenClaimService.cs.
3. ReadCustomerByReference, then CreateCustomer if absent. Use the existing EF Identity store in src/Infrastructure/Identity/AppIdentityDbContext.cs for write claims.
4. ListCustomerSubscriptions for account reads and duplicate checks, then CreateSubscription for a new plan. Verify with tests and the sandbox.

## 2. CONTRACT SHEET

Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Paths relative to sdk/dotnet. Names in signatures expand under MaxioAdvancedBilling with Requests.<controller> for request records, Core.RequestOptions, Models for payloads, Models.Enums for enums, Errors for typed errors and Core.ErrorResponse.RawError for B and all A fallbacks (TryGetRawError). Source pages under map/operations plus same-name files in src/MaxioAdvancedBilling following those namespaces. ? denotes optional.

| Controller and signature | Request and JSON body | Response | Error and paging | Source |
|---|---|---|---|---|
| ProductFamilies.ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | ProductFamilyId required string prefixed handle:, Page int default 1, PerPage int default 20 max 200, IncludeArchived bool? | IReadOnlyList<ProductResponse> each Product (product) required, fields below | A ListProductsForProductFamilyError.TryGetString 404 string, manual pages | ProductFamilies.md, ListProductsForProductFamilyRequest.cs, Product.cs |
| Customers.ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Reference required string | CustomerResponse.Customer (customer) required, Id (id) int?, Reference (reference) string? | B, none | Customers.md, Customer.cs |
| Customers.CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Body CreateCustomerRequest? with required Customer (customer) CreateCustomer, required strings FirstName (first_name), LastName (last_name), Email (email), unique Reference (reference) string?. Omit optional locale, address and tax data | CustomerResponse as above | A CreateCustomerError.TryGetCustomerErrorResponseModel 422 CustomerErrorResponseModel, none | Customers.md, Api/Customers.cs, CreateCustomer.cs |
| Customers.ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | CustomerId required int | IReadOnlyList<SubscriptionResponse>, fields below | B, all for customer | Customers.md, Api/Customers.cs, Subscription.cs |
| Subscriptions.CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Body CreateSubscriptionRequest? with required Subscription (subscription) CreateSubscription. ProductHandle (product_handle) string?, CustomerId (customer_id) int?, Reference (reference) string?. Omit alternative IDs, new customer attributes, custom prices, components and payment data | SubscriptionResponse as below | A CreateSubscriptionError.TryGetErrorListResponseModel 422 ErrorListResponseModel, none | Subscriptions.md, Api/Subscriptions.cs, CreateSubscription.cs |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
|---|---|---|
| Only exact handles of plans offered for the configured family may be purchased | CreateSubscription ← ListProductsForProductFamily | SubscriptionService.SubscribeAsync before either write |
| Customer ID belongs to the authenticated user | CreateSubscription ← ReadCustomerByReference or CreateCustomer | SubscriptionService.SubscribeAsync before enrollment |

| Model | Members | Source |
|---|---|---|
| Product | Name (name) and Handle (handle) string?, PriceInCents (price_in_cents) long?, Interval (interval) int?, IntervalUnit (interval_unit) IntervalUnit?, ArchivedAt (archived_at) DateTimeOffset?, ProductFamily (product_family) ProductFamily? with Handle (handle) string? | Models/Product.cs, ProductFamily.cs |
| SubscriptionResponse | Subscription (subscription) Subscription? with Id (id) int?, Customer (customer) Customer?, Reference (reference) string?, Product (product) Product?, State (state) SubscriptionState?, NextAssessmentAt (next_assessment_at) DateTimeOffset?, Currency (currency) string? | Models/SubscriptionResponse.cs, Subscription.cs |
| IntervalUnit | Day day, Month month. Preserve open values | Models/Enums/IntervalUnit.cs |
| CreateSubscription.PaymentCollectionMethod (payment_collection_method) | CollectionMethod? · Automatic automatic, Remittance remittance, Prepaid prepaid, Invoice invoice. Use Remittance for cardless enrollment | Models/CreateSubscription.cs, Models/Enums/CollectionMethod.cs |
| SubscriptionState | Pass through Value including pending, failed_to_create, trialing, assessing, active, soft_failure, past_due, suspended, canceled, expired, paused, unpaid, trial_ended, on_hold, awaiting_signup and unknowns | Models/Enums/SubscriptionState.cs |

MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBillingClientOptions) via AddMaxioAdvancedBillingClient. Core.Authentication.Basic.BasicAuthCredentials with Username from Maxio:ApiKey and protocol Password x. Servers.ServerEnvironment.Us, Server.Production.Us.Site or BaseUrl. Source sdk-map.md.

## 3. Trap notes

- Setup, plugin build portability — **MUST load dotnet-getting-started**
- Setup, DNS lifetime — **MUST load dotnet-client-initialization**
- Setup, missing credentials — **MUST load dotnet-authentication**
- Browse, parameter order and cancellation — **MUST load dotnet-calling-endpoints**
- Enrollment, nullable models and new states — **MUST load dotnet-models**
- Enrollment, mismatched response bodies — **MUST load dotnet-error-handling**
- All calls, retries and timeout scope — **MUST load dotnet-configuration-resilience**
- Verification, transport fidelity — **MUST load dotnet-testing**

## 4. REQUIRED READING

- maxio-advanced-billing:dotnet-getting-started · SDK reference
- maxio-advanced-billing:dotnet-client-initialization · DI
- maxio-advanced-billing:dotnet-authentication · credentials
- maxio-advanced-billing:dotnet-calling-endpoints · operations
- maxio-advanced-billing:dotnet-models · payloads
- maxio-advanced-billing:dotnet-error-handling · a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).
- maxio-advanced-billing:dotnet-configuration-resilience · transport
- maxio-advanced-billing:dotnet-testing · handler tests

## 5. PRODUCTION READINESS

| # | Concern | Decision |
|---|---|---|
|1|Credential fail-fast|Validate Maxio:ApiKey and ProductFamilyHandle at startup. Require Subdomain unless BaseUrl supplied. Fixed nonblank protocol password.|
|2|Secret sourcing & rotation|Development user secrets and deployment configuration. Singleton captures options on first resolution. Restart on rotation.|
|3|Total timeout budget|30 seconds via linked cancellation for billing work, 6 seconds per attempt. Reserve up to 8 additional seconds for reconciliation after an interrupted write.|
|4|Retries|One GET retry. MaxRetries = 0 for both writes.|
|5|Idempotency|Neither write has a caller key. Claim locally then reconcile using stable references.|
|6|Observability|Warning for provider failures with type and HTTP status, information for successful creates, application trace scope. Typed errors declare no correlation identifier.|
|7|Sensitive data|Personal data only in JSON. Explicit null logger factory, LogRequestBody false, no form keys, no raw bodies or exception messages.|
|8|Environment|Production Us https://{site}.chargify.com and Eu https://{site}.ebilling.maxio.com. Ebb both https://events.chargify.com/{site} unused. Only Production Us used, development sandbox site and key, deployment's own site or verbatim Maxio:BaseUrl. No SDK sandbox enum.|
|9|Concurrency|Identity database primary keys below, release definitive refusals.|
|10|Partial results|Plans signal truncation below.|
|11|Unknown outcomes|Re-read in catch. Unresolved claims block new writes, subsequent reads check provider.|
|12|Missing local records|Always resolve customer by reference, then list their provider subscriptions even without claims.|

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
|---|---|---|---|---|
|CreateCustomer|Identity BillingClaims per site and user|Primary key|TryClaimAsync catches SQL duplicate or in-memory ArgumentException|BillingWrites.TryClaimAsync → SubscriptionService.CreateCustomerAsync|
|CreateSubscription|Identity BillingClaims per site, user and plan|Primary key|TryClaimAsync catches SQL duplicate or in-memory ArgumentException|BillingWrites.TryClaimAsync → SubscriptionService.CreateSubscriptionAsync|

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
|---|---|---|---|
|ListProductsForProductFamily|50 pages of 200|IsTruncated|SubscriptionService.ListPlansAsync|

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
|---|---|---|---|---|
|CreateCustomer|ReadCustomerByReference|Identity user reference|BillingWrites.CreateOnceAsync catch → SubscriptionService.FindCustomerAsync|SubscriptionTests.ReconcilesBothDroppedWriteResponsesWithoutReposting|
|CreateSubscription|ListCustomerSubscriptions|Customer and subscription reference|BillingWrites.CreateOnceAsync catch → SubscriptionService.ListAsync|SubscriptionTests.ReconcilesBothDroppedWriteResponsesWithoutReposting|

## 6. Assumptions & Blockers

- SubscriptionService.SubscribeAsync requires explicit plan choice, one enrollment per shopper per handle. CreateCustomerAsync supplies generic names because Identity lacks profile names.
- Sandbox verified · Treat only customer lookup HTTP 404 as missing, validate identities and response fields before accepting success. A subscription may have no product, exclude those from plan membership.
- No planning blockers. In-memory Identity and claims last one process.

## 7. Source labels

SDK facts use the map and referenced files above. UNVERIFIED denotes a live check. Application decisions use the implementing member once built.
