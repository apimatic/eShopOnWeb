# Maxio Advanced Billing integration

## 1. Scope & sequence

|Step|Work|Exemplar|
|---|---|---|
|1|Bind PublicApi settings and register the plugin SDK singleton|src/PublicApi/Program.cs|
|2|Persist duplicate claims in the existing SQL Server or in-memory context|src/Infrastructure/Data/CatalogContext.cs|
|3|ListProductsForProductFamily and project active plans|src/PublicApi/CatalogItemEndpoints/CatalogItemListPagedEndpoint.cs|
|4|ReadCustomerByReference, CreateCustomer, ListCustomerSubscriptions and CreateSubscription with reconciliation|src/Infrastructure/Identity/IdentityTokenClaimService.cs|
|5|Expose authenticated PublicApi endpoints and test with an SDK transport double and sandbox smoke run|src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs|

## 2. CONTRACT SHEET

Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Notation below expands M = MaxioAdvancedBilling.Models, E = MaxioAdvancedBilling.Errors, R = MaxioAdvancedBilling.Requests, C = MaxioAdvancedBilling.Core, Raw = C.ErrorResponse.RawError. Signature tail T = `C.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default`. All return Task of the envelope. A = C.Exceptions.ApiException of indicated E type with TryGetRawError(out Raw?) fallback. B = C.Exceptions.ApiException of Raw (StatusCode, ReadAsBytes, ReadAsString, ReadAsJson). Paths relative to sdk/dotnet, operation pages under map/operations, models in src/MaxioAdvancedBilling/Models.

|Controller|Signature|Record fields|Body|Response|Errors|Pages|Source|
|---|---|---|---|---|---|---|---|
|ProductFamilies|ListProductsForProductFamily(R.ProductFamilies.ListProductsForProductFamilyRequest request, T)|ProductFamilyId required string prefixed handle:, Page int 1, PerPage int 20 max 200, IncludeArchived bool?|none|IReadOnlyList<M.ProductResponse>, required Product (product) M.Product|A E.ListProductsForProductFamilyError TryGetString(out string?) 404|manual|ProductFamilies.md, ProductResponse.cs|
|Customers|ReadCustomerByReference(R.Customers.ReadCustomerByReferenceRequest request, T)|Reference required string|none|M.CustomerResponse required Customer (customer) M.Customer|B|none|Customers.md, CustomerResponse.cs|
|Customers|CreateCustomer(R.Customers.CreateCustomerOperationRequest request, T)|Body M.CreateCustomerRequest?|Customer (customer) M.CreateCustomer required, FirstName (first_name), LastName (last_name), Email (email) required strings, Reference (reference) string? unique. Omit country and tax identifiers.|M.CustomerResponse as above|A E.CreateCustomerError TryGetCustomerErrorResponseModel(out M.CustomerErrorResponseModel?) 422|none|Customers.md, CreateCustomer.cs, Api/Customers.cs|
|Customers|ListCustomerSubscriptions(R.Customers.ListCustomerSubscriptionsRequest request, T)|CustomerId required int|none|IReadOnlyList<M.SubscriptionResponse>, Subscription (subscription) M.Subscription?|B|none|Customers.md, SubscriptionResponse.cs|
|Subscriptions|CreateSubscription(R.Subscriptions.CreateSubscriptionOperationRequest request, T)|Body M.CreateSubscriptionRequest?|Subscription (subscription) M.CreateSubscription required. ProductHandle (product_handle) string?, CustomerId (customer_id) int?, Reference (reference) string?, PaymentCollectionMethod (payment_collection_method) M.Enums.CollectionMethod?. Use handle and customer ID, omit product ID, customer attributes/reference, price point overrides and payment profile.|M.SubscriptionResponse as above|A E.CreateSubscriptionError TryGetErrorListResponseModel(out M.ErrorListResponseModel?) 422|none|Subscriptions.md, CreateSubscription.cs, Api/Subscriptions.cs|

### CROSS-OPERATION INVARIANTS

|Invariant|Operations|Enforced where|
|---|---|---|
|Requested handle belongs to the current offered set|CreateSubscription ← ListProductsForProductFamily|SubscriptionService.SubscribeAsync before either create|
|Customer ID comes only from the authenticated account's reference|CreateSubscription and ListCustomerSubscriptions ← ReadCustomerByReference or CreateCustomer|SubscriptionService validates reference before using ID|

|Shape|Fields and wire names|Source|
|---|---|---|
|M.Product|Handle (handle), Name (name) string?, PriceInCents (price_in_cents) long?, Interval (interval) int?, IntervalUnit (interval_unit) M.Enums.IntervalUnit?, ArchivedAt (archived_at) DateTimeOffset?, ProductFamily (product_family) M.ProductFamily? with Handle (handle) string?, RequireCreditCard (require_credit_card) bool?|Product.cs, ProductFamily.cs|
|M.Customer|Id (id) int?, Reference (reference) string?|Customer.cs|
|M.Subscription|Id (id) int?, Reference (reference) and Currency (currency) string?, Product (product) M.Product?, Customer (customer) M.Customer?, State (state) M.Enums.SubscriptionState?, NextAssessmentAt (next_assessment_at) DateTimeOffset?|Subscription.cs|
|M.Enums.IntervalUnit|Day day, Month month|Enums/IntervalUnit.cs|
|M.Enums.SubscriptionState|Preserve wire Value including unknowns. Pending pending, FailedToCreate failed_to_create, Trialing trialing, Assessing assessing, Active active, SoftFailure soft_failure, PastDue past_due, Suspended suspended, Canceled canceled, Expired expired, Paused paused, Unpaid unpaid, TrialEnded trial_ended, OnHold on_hold, AwaitingSignup awaiting_signup|Enums/SubscriptionState.cs|
|M.Enums.CollectionMethod|Remittance remittance for Relationship Invoicing without card collection. Automatic automatic, Prepaid prepaid, Invoice invoice (legacy)|Enums/CollectionMethod.cs, CreateSubscription.cs|
|Client|MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient httpClient, MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions options), BasicAuth C.Authentication.Basic.BasicAuthCredentials Username sourced from Maxio:ApiKey, protocol Password x, Server.Production.Us.Site or BaseUrl|sdk-map.md|

## 3. Trap notes

- Step 1. Singleton lifetime affects DNS freshness. MUST load dotnet-client-initialization
- Step 1. Misconfigured credential precedence can break authentication. MUST load dotnet-authentication
- Step 1. Timeout scope and retries can multiply latency and duplicate writes. MUST load dotnet-configuration-resilience
- Step 3. Request argument shape and page handling affect completeness. MUST load dotnet-calling-endpoints
- Step 3. Open enums and nullable envelopes affect mapping. MUST load dotnet-models
- Step 4. Transport and schema errors can mask a committed write. MUST load dotnet-error-handling
- Step 5. Mocking at the wrong layer hides serialization bugs. MUST load dotnet-testing

## 4. REQUIRED READING

- maxio-advanced-billing:dotnet-client-initialization — 1
- maxio-advanced-billing:dotnet-authentication — 1
- maxio-advanced-billing:dotnet-configuration-resilience — 1, 3, 4
- maxio-advanced-billing:dotnet-calling-endpoints — 3, 4
- maxio-advanced-billing:dotnet-models — 3, 4
- maxio-advanced-billing:dotnet-error-handling — 4
- maxio-advanced-billing:dotnet-testing — 5

a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

|#|Concern|Decision|
|---|---|---|
|1|Credentials|Fail startup on blank Maxio:ApiKey or Maxio:ProductFamilyHandle, require valid Maxio:Subdomain unless Maxio:BaseUrl overrides it. Protocol password fixed by map.|
|2|Rotation|PublicApi configuration from user secrets or environment, SDK singleton captures options once at first resolution. Restart to rotate.|
|3|Budget|30 seconds per API operation via linked cancellation token, 6 seconds per SDK attempt.|
|4|Retry|One read retry, per-write MaxRetries = 0.|
|5|Idempotency|Neither write has a key. Stable account and account/plan references, reconcile via provider reads.|
|6|Observability|Warnings for provider failures with status and local trace, errors for unexpected faults. No correlation ID declared on either error body.|
|7|Sensitive|JSON only, explicit LoggerFactory, LogRequestBody false, no form keys. Avoid logging URLs, bodies, email and credentials.|
|8|Environment|Production group Us https://{site}.chargify.com by default, Eu https://{site}.ebilling.maxio.com via override. Ebb unused, both regions https://events.chargify.com/{site}. No sandbox enum. Use sandbox site credentials for development and isolated stub for tests.|
|9|Concurrency|Catalog primary keys before writes. See duplicate claims.|
|10|Partial results|Bounded family list signals truncation, refuse unconfirmed selections.|
|11|Unknown outcomes|Keep unresolved claims, reconcile immediately and on subsequent lookups. Never blindly repeat an uncertain POST.|
|12|Missing records|Always resolve customer reference and list from provider before answering. A missing local claim cannot hide subscriptions.|

### DUPLICATE CLAIMS

|Write|Where the claim is stored|What rejects the second one|Where that rejection is caught|Where in the code|
|---|---|---|---|---|
|CreateCustomer|CatalogContext billing claim per site/user|Primary key|TryClaimAsync catches SQL duplicate or in-memory duplicate|BillingClaims.TryClaimAsync → SubscriptionService.CreateCustomerAsync|
|CreateSubscription|CatalogContext billing claim per site/user/plan|Primary key|TryClaimAsync catches SQL duplicate or in-memory duplicate|BillingClaims.TryClaimAsync → SubscriptionService.CreateSubscriptionAsync|

### PAGED READS

|Read|What caps it|How the caller learns the answer was cut short|Where in the code|
|---|---|---|---|
|ListProductsForProductFamily|20 pages of 200|IsTruncated|SubscriptionService.ListPlansAsync|

### UNKNOWN OUTCOMES

|Write|The operation you re-read with|The reference you search by|Where in the code|The test that fails the connection|
|---|---|---|---|---|
|CreateCustomer|ReadCustomerByReference|Account reference|BillingClaims.EnsureAsync catch → SubscriptionService.LookupCustomerAsync|SubscriptionTests.ReconcilesLostCreateResponseWithoutResending (customer)|
|CreateSubscription|ListCustomerSubscriptions|Reference-resolved customer ID and exact family and product handles|BillingClaims.EnsureAsync catch → SubscriptionService.ListSubscriptionsAsync|SubscriptionTests.ReconcilesLostCreateResponseWithoutResending (subscription)|

## 6. Assumptions & Blockers

One enrollment per shopper and plan. Require an explicit handle. Identity has email but no names, so use neutral display names. No card collection, usage billing or checkout changes. No planning blockers.

## 7. Source labels

SDK sources above are plugin-relative. The sandbox confirmed 404 for a missing customer, successful remittance enrollment, and a transient pending state during concurrent reads. Preserve the provider's state and nullable billing date.
