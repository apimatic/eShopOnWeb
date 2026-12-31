# Maxio Advanced Billing plan

## 1. Scope & sequence

1. Configure the plugin SDK and Identity storage. Follow the DI pattern in src/PublicApi/Program.cs and EF conventions in src/Infrastructure/Identity/AppIdentityDbContext.cs.
2. ListProductsForProductFamily for both catalog and enrollment validation.
3. ReadCustomerByReference, CreateCustomer if absent, ListCustomerSubscriptions, CreateSubscription if absent. Read back through the two customer reads on account requests.
4. Expose JWT endpoints following src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs. Exercise the SDK with HTTP handler tests and verify against the supplied sandbox.

## 2. CONTRACT SHEET

Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Namespace substitutions for the tables under plugin sdk/dotnet/src/MaxioAdvancedBilling are M = MaxioAdvancedBilling.Models, R = MaxioAdvancedBilling.Requests, E = MaxioAdvancedBilling.Errors, C = MaxioAdvancedBilling.Core, S = MaxioAdvancedBilling.Servers. Each signature below ends with `RequestOptions? requestOptions = null, CancellationToken cancellationToken = default` (C.RequestOptions). Responses are Task of the listed type. ! means required. Each A includes TryGetRawError(out C.ErrorResponse.RawError?) fallback. B is C.ErrorResponse.RawError with StatusCode, ReadAsBytes, ReadAsString and ReadAsJson<T>. Sources include the same-named records and Api controller under that SDK root.

|Controller|Method|Request|Body|Response|Error|Pages|Source|
|---|---|---|---|---|---|---|---|
|ProductFamilies|ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)|R.ProductFamilies.ListProductsForProductFamilyRequest ProductFamilyId string! (handle: prefix), Page int=1, PerPage int=20 max 200, IncludeArchived bool?|–|IReadOnlyList<M.ProductResponse> Product(product) M.Product!|A E.ListProductsForProductFamilyError 404 TryGetString(string?)|manual|map/operations/ProductFamilies.md|
|Customers|ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)|R.Customers.ReadCustomerByReferenceRequest Reference string!|–|M.CustomerResponse Customer(customer) M.Customer!|B|none|map/operations/Customers.md|
|Customers|CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)|R.Customers.CreateCustomerOperationRequest Body M.CreateCustomerRequest?|Customer(customer) M.CreateCustomer! FirstName(first_name), LastName(last_name), Email(email) string!, Reference(reference) string? unique. Omit address, tax and locale.|M.CustomerResponse Customer(customer) M.Customer!|A E.CreateCustomerError 422 TryGetCustomerErrorResponseModel(M.CustomerErrorResponseModel?)|none|map/operations/Customers.md|
|Customers|ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)|R.Customers.ListCustomerSubscriptionsRequest CustomerId int!|–|IReadOnlyList<M.SubscriptionResponse> Subscription(subscription) M.Subscription?|B|none|map/operations/Customers.md|
|Subscriptions|CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)|R.Subscriptions.CreateSubscriptionOperationRequest Body M.CreateSubscriptionRequest?|Subscription(subscription) M.CreateSubscription! ProductHandle(product_handle) string?, CustomerId(customer_id) int?, Reference(reference) string?, PaymentCollectionMethod(payment_collection_method) M.Enums.CollectionMethod?. Use handle and existing customer alternative, omit product ID, price overrides, customer attributes, payment profile and components.|M.SubscriptionResponse Subscription(subscription) M.Subscription?|A E.CreateSubscriptionError 422 TryGetErrorListResponseModel(M.ErrorListResponseModel?)|none|map/operations/Subscriptions.md|

### CROSS-OPERATION INVARIANTS

|Invariant|Operations|Enforced where|
|---|---|---|
|Requested handle must be offered from the configured family|CreateSubscription ← ListProductsForProductFamily|SubscriptionService.SubscribeAsync before either write|

|Type|Fields or wire values|Source|
|---|---|---|
|M.Product|Handle(handle), Name(name) string?, PriceInCents(price_in_cents) long?, Interval(interval) int?, IntervalUnit(interval_unit) M.Enums.IntervalUnit?, ArchivedAt(archived_at) DateTimeOffset?, RequireCreditCard(require_credit_card) bool?, ProductFamily(product_family) M.ProductFamily? with Handle(handle) string?|Models/Product.cs, Models/ProductFamily.cs|
|M.Customer|Id(id) int?, Reference(reference) string?|Models/Customer.cs|
|M.Subscription|Id(id) int?, Customer(customer) M.Customer?, Product(product) M.Product?, Reference(reference) string?, Currency(currency) string?, State(state) M.Enums.SubscriptionState?, NextAssessmentAt(next_assessment_at), CurrentPeriodEndsAt(current_period_ends_at) DateTimeOffset?|Models/Subscription.cs|
|M.Enums.IntervalUnit|Day day, Month month. Preserve Value.|Models/Enums/IntervalUnit.cs|
|M.Enums.SubscriptionState|pending, failed_to_create, trialing, assessing, active, soft_failure, past_due, suspended, canceled, expired, paused, unpaid, trial_ended, on_hold, awaiting_signup. Preserve Value.|Models/Enums/SubscriptionState.cs|
|M.Enums.CollectionMethod|Automatic automatic, Remittance remittance, Prepaid prepaid, Invoice invoice|Models/Enums/CollectionMethod.cs|
|MaxioAdvancedBilling.MaxioAdvancedBillingClient|HttpClient and MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions via AddMaxioAdvancedBillingClient singleton. BasicAuth C.Authentication.Basic.BasicAuthCredentials Username = Maxio:ApiKey, Password = x. Server.Production.Us.Site replaces default subdomain, BaseUrl overrides template.|sdk-map.md, ServiceCollectionExtensions.cs|

## 3. Trap notes

- 1. Client lifetime can retain stale DNS. MUST load dotnet-client-initialization
- 1. Missing credential parts can fail late. MUST load dotnet-authentication
- 1–3. Timeout scope, repeated sends and partial pages can mislead shoppers. MUST load dotnet-configuration-resilience
- 2–3. Wrong envelope or positional cancellation arguments break calls. MUST load dotnet-calling-endpoints
- 2–3. Open enums and nullable fields can lose provider data. MUST load dotnet-models
- 2–4. Drifted payloads can bypass narrow handlers. MUST load dotnet-error-handling
- 4. Transport fakes can miss retry behavior. MUST load dotnet-testing

## 4. REQUIRED READING

- maxio-advanced-billing:dotnet-getting-started · SDK reference and map
- maxio-advanced-billing:dotnet-client-initialization · DI
- maxio-advanced-billing:dotnet-authentication · credentials
- maxio-advanced-billing:dotnet-configuration-resilience · transport and paging
- maxio-advanced-billing:dotnet-calling-endpoints · reads and writes
- maxio-advanced-billing:dotnet-models · projections
- maxio-advanced-billing:dotnet-error-handling · boundary
- maxio-advanced-billing:dotnet-testing · verification

a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

|#|Decision|
|---|---|
|1|Validate Maxio:ApiKey, Maxio:ProductFamilyHandle and Maxio:Subdomain (unless Maxio:BaseUrl overrides) at startup. Basic password fixed by SDK contract.|
|2|User secrets or configuration. Singleton options built on first resolution. Restart on rotation.|
|3|25s linked deadline on the SDK path plus up to 5s to reconcile a write, 6s per SDK attempt.|
|4|One read retry, C.RequestOptions.MaxRetries = 0 for each write.|
|5|Neither write has a caller-supplied key. Claim first and reconcile by customer reference or customer plus plan.|
|6|Warning with operation, status and local trace for failures. No declared correlation ID on these error bodies.|
|7|JSON only. No form keys. Explicit logger factory, body logging off, omit personal data and credentials.|
|8|Production Us https://{site}.chargify.com by default, Eu https://{site}.ebilling.maxio.com via override. Ebb Us/Eu https://events.chargify.com/{site} unused. No sandbox enum. Development uses the supplied sandbox tenant, automated tests use fakes.|
|9|Identity database primary keys as below.|
|10|Reject incomplete catalogs with a gateway problem.|
|11|Re-read on ambiguous outcomes. Retain unresolved claims and check provider on subsequent requests.|
|12|Always resolve the customer by reference and list live subscriptions even without local rows.|

### DUPLICATE CLAIMS

|Write|Where the claim is stored|What rejects the second one|Where that rejection is caught|Where in the code|
|---|---|---|---|---|
|CreateCustomer|Identity billing claim per site and user|Primary key|TryClaimAsync handles SQL duplicate and in-memory collision|BillingWrites.TryClaimAsync → SubscriptionService.CreateCustomerAsync|
|CreateSubscription|Identity billing claim per site, user and plan|Primary key|TryClaimAsync handles SQL duplicate and in-memory collision|BillingWrites.TryClaimAsync → SubscriptionService.CreateSubscriptionAsync|

### PAGED READS

|Read|What caps it|How the caller learns the answer was cut short|Where in the code|
|---|---|---|---|
|ListProductsForProductFamily|25 pages of 200|502 ProblemDetails|SubscriptionService.PlansAsync → BillingEndpointFilter.InvokeAsync|

### UNKNOWN OUTCOMES

|Write|The operation you re-read with|The reference you search by|Where in the code|The test that fails the connection|
|---|---|---|---|---|
|CreateCustomer|ReadCustomerByReference|Identity-based reference|BillingWrites.EnsureAsync catch → SubscriptionService.FindCustomerAsync|SubscriptionTests.ReconcilesLostResponseBeforeReturning(customer)|
|CreateSubscription|ListCustomerSubscriptions|Verified customer and product handle|BillingWrites.EnsureAsync catch → SubscriptionService.ListAsync|SubscriptionTests.ReconcilesLostResponseBeforeReturning(subscription)|

## 6. Assumptions & blockers

One enrollment per account and plan. Identity has no name fields, so use neutral customer names and the account email. No card capture. No blockers.

## 7. Source labels

Contract sources are relative to sdk/dotnet. Sandbox verification confirmed a 404 for an absent customer reference and active enrollment with CollectionMethod.Remittance. A concurrent read can briefly see pending before the next assessment date is available.
