# Subscription integration

## 1. Scope & sequence

1. Configure the plugin SDK in PublicApi. Use the JWT convention of `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs`, the user lookup of `src/Infrastructure/Identity/IdentityTokenClaimService.cs` and EF storage in `src/Infrastructure/Identity/AppIdentityDbContext.cs`.
2. Browse and validate the catalog with ListProducts.
3. Resolve the shopper with ReadCustomerByReference and, if absent on enrollment, CreateCustomer.
4. ListCustomerSubscriptions powers account reads, duplicate detection and reconciliation. CreateSubscription only for a newly claimed selection.
5. Exercise authenticated routes with simulated HTTP failures, then verify against the assigned sandbox.

## 2. CONTRACT SHEET

Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Notation for fully qualified names below uses M = MaxioAdvancedBilling.Models, E = MaxioAdvancedBilling.Errors, R = MaxioAdvancedBilling.Requests. All signatures end in `RequestOptions? requestOptions = null, CancellationToken cancellationToken = default` (… below) and return Task of the indicated type. ? means optional. Case B is ApiException of MaxioAdvancedBilling.Core.ErrorResponse.RawError with StatusCode, ReadAsBytes(), ReadAsString(), ReadAsJson<T>(). Case A additionally has TryGetRawError(out RawError?) fallback.

|Controller and method|Request members|JSON body|Response|Error|Paging|Source|
|---|---|---|---|---|---|---|
|Products.ListProducts(R.Products.ListProductsRequest request, …)|Page int default 1, PerPage int default 20 max 200, IncludeArchived bool?|none|IReadOnlyList<M.ProductResponse> → Product(product) M.Product|B|manual|map/operations/Products.md, Requests/Products/ListProductsRequest.cs|
|Customers.ReadCustomerByReference(R.Customers.ReadCustomerByReferenceRequest request, …)|Reference string required|none|M.CustomerResponse → Customer(customer) M.Customer|B|none|map/operations/Customers.md|
|Customers.CreateCustomer(R.Customers.CreateCustomerOperationRequest request, …)|Body M.CreateCustomerRequest?|Customer(customer) M.CreateCustomer with FirstName(first_name), LastName(last_name), Email(email) required string, Reference(reference) string? unique. Omit optional address and tax fields.|M.CustomerResponse as above|A E.CreateCustomerError.TryGetCustomerErrorResponseModel(out M.CustomerErrorResponseModel?) 422, Errors(errors) M.AnyOf.ErrorsCustomerErrorResponse?|none|map/operations/Customers.md, Api/Customers.cs, Models/CreateCustomer.cs|
|Customers.ListCustomerSubscriptions(R.Customers.ListCustomerSubscriptionsRequest request, …)|CustomerId int required|none|IReadOnlyList<M.SubscriptionResponse> → Subscription(subscription) M.Subscription?|B|none|map/operations/Customers.md, Api/Customers.cs|
|Subscriptions.CreateSubscription(R.Subscriptions.CreateSubscriptionOperationRequest request, …)|Body M.CreateSubscriptionRequest?|Subscription(subscription) M.CreateSubscription required, ProductHandle(product_handle) string?, CustomerId(customer_id) int?, Reference(reference) string?, PaymentCollectionMethod(payment_collection_method) M.Enums.CollectionMethod? = Remittance. Use existing customer and default product pricing, omit customer attributes, product ID, price point overrides, components and payment profile.|M.SubscriptionResponse as above|A E.CreateSubscriptionError.TryGetErrorListResponseModel(out M.ErrorListResponseModel?) 422, Errors(errors) IReadOnlyList<string> required|none|map/operations/Subscriptions.md, Api/Subscriptions.cs, Models/CreateSubscription.cs|

### CROSS-OPERATION INVARIANTS

|Invariant|Operations|Enforced where|
|---|---|---|
|Exact handle must appear in the active configured family with an available cardless plan|CreateSubscription ← ListProducts|SubscriptionService.SubscribeAsync before any write|
|Customer belongs to the server-resolved Identity user|CreateSubscription and ListCustomerSubscriptions ← ReadCustomerByReference or CreateCustomer|SubscriptionService validates returned reference and ID|

|Type|Read fields and values|Source|
|---|---|---|
|M.Product|Handle(handle), Name(name) string?, PriceInCents(price_in_cents) long?, Interval(interval) int?, IntervalUnit(interval_unit) M.Enums.IntervalUnit?, ArchivedAt(archived_at) DateTimeOffset?, RequireCreditCard(require_credit_card) bool?, ProductFamily(product_family) M.ProductFamily? with Handle(handle) string?, ArchivedAt(archived_at) DateTimeOffset?|Models/Product.cs, Models/ProductFamily.cs|
|M.Customer|Id(id) int?, Reference(reference) string?|Models/Customer.cs|
|M.Subscription|Id(id) int?, Reference(reference), Currency(currency) string?, State(state) M.Enums.SubscriptionState?, ProductPriceInCents(product_price_in_cents) long? overrides current price, NextAssessmentAt(next_assessment_at) and CurrentPeriodEndsAt(current_period_ends_at) DateTimeOffset?, Product(product) M.Product?, Customer(customer) M.Customer?|Models/Subscription.cs|
|M.Enums.CollectionMethod|Remittance/remittance for invoicing without a payment profile. The sandbox rejected the default with HTTP 422.|Models/Enums/CollectionMethod.cs|
|M.Enums.IntervalUnit|Day/day, Month/month|Models/Enums/IntervalUnit.cs|
|M.Enums.SubscriptionState|Forward wire Value including pending, failed_to_create, trialing, assessing, active, soft_failure, past_due, suspended, canceled, expired, paused, unpaid, trial_ended, on_hold, awaiting_signup|Models/Enums/SubscriptionState.cs|
|MaxioAdvancedBilling.MaxioAdvancedBillingClient|HttpClient + MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions. BasicAuth = MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials with Username from Maxio:ApiKey and Password x. Server.Production.Us.Site or BaseUrl override.|sdk-map.md|

## 3. Trap notes

- Step 1, SDK portability affects other builders. MUST load maxio-advanced-billing:dotnet-getting-started
- Step 1, client lifetime affects rotation. MUST load maxio-advanced-billing:dotnet-client-initialization
- Step 1, credential precedence can send the wrong credential. MUST load maxio-advanced-billing:dotnet-authentication
- Steps 1–4, retry scope and paging affect latency and duplicate writes. MUST load maxio-advanced-billing:dotnet-configuration-resilience
- Steps 2–4, operation and body records differ, causing malformed calls. MUST load maxio-advanced-billing:dotnet-calling-endpoints
- Steps 2–4, open enums and optional fields can hide incomplete data. MUST load maxio-advanced-billing:dotnet-models
- Steps 2–4, unexpected errors can escape typed catches. MUST load maxio-advanced-billing:dotnet-error-handling
- Step 5, transport stubs can miss real serialization problems. MUST load maxio-advanced-billing:dotnet-testing

## 4. REQUIRED READING

- maxio-advanced-billing:dotnet-getting-started — SDK reference
- maxio-advanced-billing:dotnet-client-initialization — DI
- maxio-advanced-billing:dotnet-authentication — credentials
- maxio-advanced-billing:dotnet-configuration-resilience — timeouts, paging and logging
- maxio-advanced-billing:dotnet-calling-endpoints — service calls
- maxio-advanced-billing:dotnet-models — projections
- maxio-advanced-billing:dotnet-error-handling — a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).
- maxio-advanced-billing:dotnet-testing — transport tests

## 5. PRODUCTION READINESS

|#|Decision|
|---|---|
|1|Validate Maxio section at startup for nonblank ApiKey, ProductFamilyHandle and usable Subdomain or BaseUrl. Basic password fixed by SDK contract.|
|2|Development user-secrets, deployed configuration. Singleton takes options at first resolution. Restart to rotate.|
|3|30 seconds for billing operations, 6 seconds per attempt. Reserve up to 5 additional seconds for independent write reconciliation on cancellation.|
|4|One retry for reads. Both creates pass MaxRetries = 0.|
|5|Neither create offers a request key. Use unique customer reference and deterministic subscription reference, guarded by EF claims.|
|6|Warnings for provider failures with operation, status and local trace identifier. No correlation field declared on these error bodies. Log no raw errors.|
|7|JSON only, no form fields. LogRequestBody off, explicit null logger factory implementation. No identity details in diagnostics.|
|8|Us default and Eu, Production group https://{site}.chargify.com and https://{site}.ebilling.maxio.com. Ebb unused, both https://events.chargify.com/{site}. No sandbox enum. Use assigned US sandbox site, other targets via site configuration or explicit BaseUrl, tests via stub.|
|9|See duplicate claims.|
|10|Fail closed at page limit, no partial catalog.|
|11|Re-read in catch and keep unresolved claims pending. Subsequent requests check Maxio before any fresh claim. The worker rechecks unresolved rows and releases reservations after 24 hours of age only if Maxio confirms absence.|
|12|Always look up by customer reference and query that customer's subscriptions, even with an empty local store.|

### DUPLICATE CLAIMS

|Write|Where the claim is stored|What rejects the second one|Where that rejection is caught|Where in the code|
|---|---|---|---|---|
|CreateCustomer|Identity DB, site and user reference|primary key|BillingClaims.TryClaimAsync catches SQL duplicate and in-memory ArgumentException|BillingClaims.TryClaimAsync → SubscriptionService.CreateCustomerAsync|
|CreateSubscription|Identity DB, site and user-plan reference|primary key|BillingClaims.TryClaimAsync catches SQL duplicate and in-memory ArgumentException|BillingClaims.TryClaimAsync → SubscriptionService.CreateSubscriptionAsync|

### PAGED READS

|Read|What caps it|How the caller learns the answer was cut short|Where in the code|
|---|---|---|---|
|ListProducts|50 pages of 200|502 ProblemDetails instead of partial success|SubscriptionService.ListPlansAsync|

### UNKNOWN OUTCOMES

|Write|The operation you re-read with|The reference you search by|Where in the code|The test that fails the connection|
|---|---|---|---|---|
|CreateCustomer|ReadCustomerByReference|Identity user reference|BillingClaims.CreateOnceAsync catch → LookupCustomerAsync, then BillingReconciliation.ExecuteAsync for pending rows|SubscriptionTests.ReconcilesDroppedCustomerAndSubscriptionResponses|
|CreateSubscription|ListCustomerSubscriptions|verified customer and plan handle, then deterministic subscription reference|BillingClaims.CreateOnceAsync catch → ListAsync, then BillingReconciliation.ExecuteAsync → ResolveClaimAsync|SubscriptionTests.ReconcilesDroppedCustomerAndSubscriptionResponses|

## 6. Assumptions & Blockers

- One enrollment per shopper and plan. Different plans are independent. Use neutral customer names because Identity supplies only email. No payment capture or lifecycle operations.
- Verified against sandbox. Treat only a 404 on customer lookup as absent. Reject incomplete or mismatched responses and retain uncertain claims. Skip productless account entries outside this family. Active subscriptions can initially lack an assessment date. SubscriptionService.Summary falls back to the scheduled period end and SubscribeAsync refreshes if both are missing.

## 7. Sources

Paths above are relative to plugin `sdk/dotnet/` or its `src/MaxioAdvancedBilling/` directory. Application choices are in sections 1, 5 and 6.
