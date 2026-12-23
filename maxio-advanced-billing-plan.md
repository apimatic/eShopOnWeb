# Maxio Advanced Billing integration

## 1. Scope and sequence

1. Configure the plugin SDK for PublicApi. Follow the shared DI pattern in src/PublicApi/Program.cs.
2. Browse ListProductsForProductFamily and validate the chosen handle. Follow the IEndpoint pattern in src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs.
3. Resolve JWT identity as in src/Infrastructure/Identity/IdentityTokenClaimService.cs. ReadCustomerByReference, then CreateCustomer if absent. Save claims in the Identity store defined in src/Infrastructure/Identity/AppIdentityDbContext.cs.
4. ListCustomerSubscriptions for account, duplicate detection and recovery. CreateSubscription for a new choice.
5. Exercise WebApplicationFactory as in tests/PublicApiIntegrationTests/ProgramTest.cs and verify against the configured sandbox.

## 2. CONTRACT SHEET

Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.

Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Names below expand with M = MaxioAdvancedBilling.Models, R = MaxioAdvancedBilling.Requests, E = MaxioAdvancedBilling.Errors, RawError = MaxioAdvancedBilling.Core.ErrorResponse.RawError. Signatures use the generated short names with those namespaces. All return Task of the indicated result. ? denotes optional.

|Controller|Signature|R record and members|M body and fields|M response|Error|Pages|Source|
|---|---|---|---|---|---|---|---|
|ProductFamilies|ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)|R.ProductFamilies.ListProductsForProductFamilyRequest ProductFamilyId string required (handle: prefix), Page int default 1, PerPage int default 20 max 200, IncludeArchived bool?|none|IReadOnlyList<M.ProductResponse> Product(product) required M.Product, see below|A E.ListProductsForProductFamilyError TryGetString string 404, TryGetRawError RawError fallback|manual|map/operations/ProductFamilies.md, Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs|
|Customers|ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)|R.Customers.ReadCustomerByReferenceRequest Reference string required|none|M.CustomerResponse Customer(customer) required M.Customer Id(id) int?, Reference(reference) string?|B RawError|none|map/operations/Customers.md, Models/Customer.cs|
|Customers|CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)|R.Customers.CreateCustomerOperationRequest Body M.CreateCustomerRequest?|Customer(customer) required M.CreateCustomer FirstName(first_name), LastName(last_name), Email(email) required string, Reference(reference) unique string?. Omit tax identifiers|M.CustomerResponse as above|A E.CreateCustomerError TryGetCustomerErrorResponseModel M.CustomerErrorResponseModel 422, TryGetRawError RawError fallback|none|map/operations/Customers.md, Api/Customers.cs, Models/CreateCustomer.cs|
|Customers|ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)|R.Customers.ListCustomerSubscriptionsRequest CustomerId int required|none|IReadOnlyList<M.SubscriptionResponse> Subscription(subscription) M.Subscription?|B RawError|none|map/operations/Customers.md, Models/Subscription.cs|
|Subscriptions|CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)|R.Subscriptions.CreateSubscriptionOperationRequest Body M.CreateSubscriptionRequest?|Subscription(subscription) required M.CreateSubscription ProductHandle(product_handle) string?, CustomerId(customer_id) int?, Reference(reference) string?. PaymentCollectionMethod(payment_collection_method) M.Enums.CollectionMethod?, ReceivesInvoiceEmails(receives_invoice_emails) string?. Supply handle and existing customer ID, use remittance because the sandbox rejected automatic collection without a payment method. Omit product ID, customer reference/attributes, specific pricing and payment profile|M.SubscriptionResponse as above|A E.CreateSubscriptionError TryGetErrorListResponseModel M.ErrorListResponseModel 422, TryGetRawError RawError fallback|none|map/operations/Subscriptions.md, Api/Subscriptions.cs, Models/CreateSubscription.cs|

### CROSS-OPERATION INVARIANTS

|Invariant|Operations|Enforced where|
|---|---|---|
|Selected handle must be in available configured family plans|CreateSubscription ← ListProductsForProductFamily|SubscriptionService.SubscribeAsync before any write|
|Customer ID must come from a verified reference for this identity|CreateSubscription ← ReadCustomerByReference or CreateCustomer|SubscriptionService.EnsureCustomerAsync|

|Type|Fields and wire names|Source|
|---|---|---|
|M.Product|Handle(handle), Name(name) string?, PriceInCents(price_in_cents) long?, Interval(interval) int?, IntervalUnit(interval_unit) M.Enums.IntervalUnit?, ArchivedAt(archived_at) DateTimeOffset?, RequireCreditCard(require_credit_card) bool?, ProductFamily(product_family) M.ProductFamily? with Handle(handle) string?|Models/Product.cs, Models/ProductFamily.cs|
|M.Subscription|Id(id) int?, Reference(reference), Currency(currency) string?, State(state) M.Enums.SubscriptionState?, Customer(customer) M.Customer?, Product(product) M.Product?, NextAssessmentAt(next_assessment_at) DateTimeOffset?|Models/Subscription.cs|
|M.Enums.CollectionMethod|Remittance (remittance) for invoice billing|Models/Enums/CollectionMethod.cs|
|M.Enums.IntervalUnit|day, month via Value|Models/Enums/IntervalUnit.cs|
|M.Enums.SubscriptionState|pending, failed_to_create, trialing, assessing, active, soft_failure, past_due, suspended, canceled, expired, paused, unpaid, trial_ended, on_hold, awaiting_signup via Value, preserve unknowns|Models/Enums/SubscriptionState.cs|
|MaxioAdvancedBilling.MaxioAdvancedBillingClient|HttpClient and MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions with BasicAuth MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials Username API key and Password literal x, both required. Production.Us or Production.Eu Site or BaseUrl under Server|sdk-map.md, Core/Authentication/Basic/BasicAuthCredentials.cs|

## 3. Trap notes

- Step 1 client lifetime affects DNS recovery. MUST load maxio-advanced-billing:dotnet-client-initialization
- Step 1 missing credentials can fail late. MUST load maxio-advanced-billing:dotnet-authentication
- Steps 1–4 retry and timeout semantics affect duplicate charges and latency. MUST load maxio-advanced-billing:dotnet-configuration-resilience
- Steps 2–4 request and body confusion breaks compilation. MUST load maxio-advanced-billing:dotnet-calling-endpoints
- Steps 2–4 nullable fields and open enums can corrupt display. MUST load maxio-advanced-billing:dotnet-models
- Steps 2–4 exception leakage can disclose customer data. MUST load maxio-advanced-billing:dotnet-error-handling
- Step 5 transport faults and HTTP failures exercise different paths. MUST load maxio-advanced-billing:dotnet-testing

## 4. REQUIRED READING

- maxio-advanced-billing:dotnet-getting-started for all contracts
- maxio-advanced-billing:dotnet-client-initialization for DI
- maxio-advanced-billing:dotnet-authentication for credentials
- maxio-advanced-billing:dotnet-configuration-resilience for transport, paging and writes
- maxio-advanced-billing:dotnet-calling-endpoints for all calls
- maxio-advanced-billing:dotnet-models for projections
- maxio-advanced-billing:dotnet-testing for HTTP stubs
- maxio-advanced-billing:dotnet-error-handling for all boundaries
- a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

|#|Concern|Decision|
|---|---|---|
|1|Credential fail-fast|Validate Maxio:ApiKey, ProductFamilyHandle and Site input (Subdomain unless BaseUrl supplied) at startup. Fixed Basic password per map.|
|2|Rotation|Bind Maxio from configuration with local user secrets. Singleton client captures options at first resolution. Restart to rotate.|
|3|Budget|8 seconds per attempt, linked 25 second overall token plus up to 5 seconds for independent write reconciliation.|
|4|Retries|Disable SDK retries and redirects for both writes.|
|5|Idempotency|Neither write has a request key. Use a unique customer reference and deterministic subscription reference with EF claims.|
|6|Observability|Warning for upstream status and category with request trace, error for unknown writes. No correlation field declared in error models.|
|7|Sensitive data|JSON personal data. NullLoggerFactory explicitly, LogRequestBody off, no forms.|
|8|Environment|Production group only, Us default https://{site}.chargify.com or Eu https://{site}.ebilling.maxio.com, override via Maxio:BaseUrl. Ebb unused (both https://events.chargify.com/{site}). No sandbox enum. Use sandbox site and key for development, stub in tests.|
|9|Concurrency|See claims. Release on definite refusal.|
|10|Partial results|Fail closed at catalog cap.|
|11|Unknown results|Immediately re-read, retain unresolved claims and return pending. A hosted service checks up to 20 due claims each minute and rechecks unresolved claims after 15 minutes without resending writes.|

### DUPLICATE CLAIMS

|Write|Where the claim is stored|What rejects the second one|Where that rejection is caught|Where in the code|
|---|---|---|---|---|
|CreateCustomer|Identity database per site and user|primary key|BillingClaimStore.TryClaimAsync checks the key after DbUpdateException or in-memory ArgumentException|BillingClaimStore.TryClaimAsync → MaxioBilling.CreateCustomerAsync|
|CreateSubscription|Identity database per site, user and plan|primary key|BillingClaimStore.TryClaimAsync checks the key after DbUpdateException or in-memory ArgumentException|BillingClaimStore.TryClaimAsync → MaxioBilling.CreateSubscriptionAsync|

### PAGED READS

|Read|What caps it|How the caller learns the answer was cut short|Where in the code|
|---|---|---|---|
|ListProductsForProductFamily|50 pages of 200|502 problem instead of partial catalog|MaxioBilling.PlansAsync throws IncompleteCatalogException, SubscriptionEndpoints.WithBillingAsync returns 502|

### UNKNOWN OUTCOMES

|Write|The operation you re-read with|The reference you search by|Where in the code|The test that fails the connection|
|---|---|---|---|---|
|CreateCustomer|ReadCustomerByReference|customer reference|SubscriptionService.CreateOnceAsync catch uses EnsureCustomerAsync lookup, BillingReconciliation.CheckPendingAsync sweeps unresolved claims|SubscriptionTests.RecoversLostCustomerAndSubscriptionResponses|
|CreateSubscription|ListCustomerSubscriptions|customer ID, plan and subscription reference|SubscriptionService.CreateOnceAsync catch uses SubscribeAsync lookup, BillingReconciliation.CheckPendingAsync sweeps unresolved claims|SubscriptionTests.RecoversLostCustomerAndSubscriptionResponses and ReconcilesDelayedConfirmationWithoutAnotherPost|

## 6. Assumptions and blockers

One enrollment per shopper and plan. Require explicit plan selection. No card capture. Identity lacks first and last names, use generic labels. In-memory claims disappear on restart. Use stable demo identities and recover from provider reads. No planning blocker.

## 7. Source labels

Paths are relative to sdk/dotnet or its src/MaxioAdvancedBilling directory in the plugin. Sandbox verification confirmed that a missing customer returns 404. MaxioBilling.FindCustomerAsync treats only this lookup status as absence.
