# Maxio Advanced Billing integration

## 1. Scope & sequence

1. Configure the plugin SDK and Identity database claims.
2. Offer plans with ListProductsForProductFamily. Recheck eligibility before enrollment.
3. ReadCustomerByReference, CreateCustomer if absent, ListCustomerSubscriptions, CreateSubscription if absent.
4. ReadCustomerByReference and ListCustomerSubscriptions for the account. Test authenticated HTTP flows and simulated failures.

Follow the Ardalis endpoint pattern in src/PublicApi/AuthEndpoints/AuthenticateEndpoint.cs, identity access in src/Infrastructure/Identity/IdentityTokenClaimService.cs and host testing in tests/PublicApiIntegrationTests/ProgramTest.cs.

## 2. CONTRACT SHEET

Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Paths relative to sdk/dotnet. Expand R = MaxioAdvancedBilling.Requests, M = MaxioAdvancedBilling.Models, E = MaxioAdvancedBilling.Errors, Raw = MaxioAdvancedBilling.Core.ErrorResponse.RawError. Signatures use generated short names with their qualification in adjacent cells. ? denotes optional, ! required. See src/MaxioAdvancedBilling/{Requests,Models,Api} under each type or controller name.

|Controller|Signature|Request members used|Body|Response|Error|Pages|Source|
|---|---|---|---|---|---|---|---|
|ProductFamilies|ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)|R.ProductFamilies.ListProductsForProductFamilyRequest ProductFamilyId string! prefixed handle:, Page int=1, PerPage int=20 max 200, IncludeArchived bool?|none|IReadOnlyList<M.ProductResponse> Product(product) M.Product!|A E.ListProductsForProductFamilyError TryGetString(string) 404, TryGetRawError(Raw)|manual page to empty|map/operations/ProductFamilies.md, Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs|
|Customers|ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)|R.Customers.ReadCustomerByReferenceRequest Reference string!|none|M.CustomerResponse Customer(customer) M.Customer!|B Raw|none|map/operations/Customers.md|
|Customers|CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)|R.Customers.CreateCustomerOperationRequest Body M.CreateCustomerRequest?|Customer(customer) M.CreateCustomer! FirstName(first_name), LastName(last_name), Email(email) string!, Reference(reference) unique string?. Omit address, locale and tax identifiers.|M.CustomerResponse as above|A E.CreateCustomerError TryGetCustomerErrorResponseModel(M.CustomerErrorResponseModel) 422, TryGetRawError(Raw)|none|map/operations/Customers.md, Models/CreateCustomer.cs|
|Customers|ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)|R.Customers.ListCustomerSubscriptionsRequest CustomerId int!|none|IReadOnlyList<M.SubscriptionResponse> Subscription(subscription) M.Subscription?|B Raw|all in one|map/operations/Customers.md, Api/Customers.cs|
|Subscriptions|CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)|R.Subscriptions.CreateSubscriptionOperationRequest Body M.CreateSubscriptionRequest?|Subscription(subscription) M.CreateSubscription! ProductHandle(product_handle) string?, CustomerId(customer_id) int?, Reference(reference) string?, PaymentCollectionMethod(payment_collection_method) M.Enums.CollectionMethod?. Omit alternate IDs, customer attributes, price overrides, components and payment profiles.|M.SubscriptionResponse as above|A E.CreateSubscriptionError TryGetErrorListResponseModel(M.ErrorListResponseModel) 422, TryGetRawError(Raw)|none|map/operations/Subscriptions.md, Api/Subscriptions.cs, Models/CreateSubscription.cs|

### CROSS-OPERATION INVARIANTS

|Invariant|Operations|Enforced where|
|---|---|---|
|The posted plan handle must exactly match an available cardless plan in the configured family|CreateSubscription ← ListProductsForProductFamily|SubscriptionService.SubscribeAsync before customer or subscription creation|
|Customer comes only from the authenticated user's reference|CreateSubscription ← ReadCustomerByReference or CreateCustomer|SubscriptionService.SubscribeAsync|

|Type|Fields or values|Source|
|---|---|---|
|M.Customer|Id(id) int?, Reference(reference) string?|Models/Customer.cs|
|M.Subscription|Id(id) int?, Customer(customer) M.Customer?, Product(product) M.Product?, Reference(reference) string?, Currency(currency) string?, State(state) M.Enums.SubscriptionState?, NextAssessmentAt(next_assessment_at) DateTimeOffset?|Models/Subscription.cs|
|M.Product|Name(name), Handle(handle) string?, PriceInCents(price_in_cents) long?, Interval(interval) int?, IntervalUnit(interval_unit) M.Enums.IntervalUnit?, ArchivedAt(archived_at) DateTimeOffset?, RequireCreditCard(require_credit_card) bool?, ProductFamily(product_family) M.ProductFamily? with Handle(handle) string?|Models/Product.cs, Models/ProductFamily.cs|
|M.Enums.SubscriptionState|Pass through pending, failed_to_create, trialing, assessing, active, soft_failure, past_due, suspended, canceled, expired, paused, unpaid, trial_ended, on_hold, awaiting_signup and unknowns|Models/Enums/SubscriptionState.cs|
|M.Enums.IntervalUnit|Day day, Month month|Models/Enums/IntervalUnit.cs|
|M.Enums.CollectionMethod|Remittance remittance for invoice collection on Relationship Invoicing|Models/Enums/CollectionMethod.cs|
|MaxioAdvancedBilling.MaxioAdvancedBillingClient|HttpClient + MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions. MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials Username from Maxio:ApiKey, Password x. Server.Production.Us.Site or BaseUrl.|sdk-map.md|

## 3. Trap notes

- Step 1, wrong environment node silently misroutes calls. MUST load dotnet-client-initialization
- Step 1, incomplete credentials break the first request. MUST load dotnet-authentication
- Steps 1–4, timeout scope and logging defaults risk delays and data leaks. MUST load dotnet-configuration-resilience
- Steps 2–4, request and body confusion breaks calls. MUST load dotnet-calling-endpoints
- Steps 2–4, nullable envelopes and open enums risk invalid projections. MUST load dotnet-models
- Steps 2–4, malformed bodies can escape typed catches. MUST load dotnet-error-handling
- Step 4, incomplete stubs can bypass wire serialization. MUST load dotnet-testing

## 4. REQUIRED READING

- maxio-advanced-billing:dotnet-client-initialization — 1
- maxio-advanced-billing:dotnet-authentication — 1
- maxio-advanced-billing:dotnet-configuration-resilience — 1–4
- maxio-advanced-billing:dotnet-calling-endpoints — 2–4
- maxio-advanced-billing:dotnet-models — 2–4
- maxio-advanced-billing:dotnet-error-handling — 2–4. a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).
- maxio-advanced-billing:dotnet-testing — 4

## 5. PRODUCTION READINESS

|#|Decision|
|---|---|
|1|Validate Maxio:ApiKey, Maxio:ProductFamilyHandle and site or override on startup. Basic password is fixed by the SDK contract.|
|2|Development user-secrets, configuration for deployments. Singleton options captured on first resolution. Restart to rotate.|
|3|30 s request budget plus up to 10 s for independent reconciliation, 8 s per attempt.|
|4|One read retry, MaxRetries = 0 on each create.|
|5|Neither create takes a caller idempotency key. Claim first and reconcile by reference and customer plan.|
|6|Warning for upstream errors with operation, status and local trace. Neither typed error model declares a provider correlation ID.|
|7|JSON only, no form keys. Disable body and HTTP logging with explicit logger factory.|
|8|Production group Us https://{site}.chargify.com by default or explicit Maxio:BaseUrl. Eu https://{site}.ebilling.maxio.com via override. Ebb Us and Eu https://events.chargify.com/{site} unused. No sandbox enum. Development uses the supplied sandbox credentials and site.|
|9|Identity database primary keys, see claims.|
|10|Expose IsTruncated on plans, fail closed on inconclusive enrollment.|
|11|Re-read after uncertain writes. Keep unresolved claims for safe subsequent reconciliation.|
|12|Always look up the customer by reference and list current subscriptions at the provider, including after local record loss.|

### DUPLICATE CLAIMS

|Write|Where the claim is stored|What rejects the second one|Where that rejection is caught|Where in the code|
|---|---|---|---|---|
|CreateCustomer|Identity database per site and user|Primary key|TryClaimAsync handles SQL duplicate and InMemory ArgumentException|BillingWrites.TryClaimAsync → SubscriptionService.CreateCustomerAsync|
|CreateSubscription|Identity database per site, user and plan|Primary key|TryClaimAsync handles SQL duplicate and InMemory ArgumentException|BillingWrites.TryClaimAsync → SubscriptionService.CreateSubscriptionAsync|

### PAGED READS

|Read|What caps it|How the caller learns the answer was cut short|Where in the code|
|---|---|---|---|
|ListProductsForProductFamily|25 pages|IsTruncated|SubscriptionService.PlansAsync|

### UNKNOWN OUTCOMES

|Write|The operation you re-read with|The reference you search by|Where in the code|The test that fails the connection|
|---|---|---|---|---|
|CreateCustomer|ReadCustomerByReference|Identity user reference|BillingWrites.EnsureAsync catch → SubscriptionService.FindCustomerAsync|SubscriptionTests.LostResponseIsReconciledWithoutResending(customer)|
|CreateSubscription|ListCustomerSubscriptions|Customer and plan handle or subscription reference|BillingWrites.EnsureAsync catch → SubscriptionService.ListAsync|SubscriptionTests.LostResponseIsReconciledWithoutResending(subscription)|

## 6. Assumptions & blockers

- SubscriptionService.SubscribeAsync implements one enrollment per shopper and plan. A repeat returns the provider's current state. No cancellation or reactivation.
- SubscriptionService.CreateCustomerAsync supplies neutral shopper labels and the Identity account email because the profile lacks personal names.
- Sandbox verified. FindCustomerAsync treats only lookup 404 as absence. CreateSubscriptionAsync uses remittance for cardless enrollment. BillingWrites.EnsureAsync reconciles ambiguous creates including incomplete success payloads.

## 7. Sources

Map and source paths above use the plugin's sdk/dotnet root, with model and API paths shortened relative to src/MaxioAdvancedBilling.
