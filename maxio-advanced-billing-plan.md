# Maxio integration plan

## 1. Scope & sequence
1. Configure SDK client and database-backed claims.
2. List products in the configured family using ListProductsForProductFamily.
3. Claim customer creation, use ReadCustomerByReference and CreateCustomer.
4. Claim subscription creation, use FindSubscription and CreateSubscription.
5. List current account subscriptions using ListSubscriptions, and reconcile unknown outcomes via reference lookups.

## 2. CONTRACT SHEET
Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

| Controller · method | Request · body · response · errors · pagination | Source |
| --- | --- | --- |
| ProductFamilies · ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest: ProductFamilyId string required, Page int, PerPage int. Returns list of MaxioAdvancedBilling.Models.ProductResponse.Product (required): Product.Handle, Name, PriceInCents, Interval, IntervalUnit, ArchivedAt. A: ListProductsForProductFamilyError.TryGetString 404, raw fallback. Manual pages. | map/operations/ProductFamilies.md; Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs; Models/Product.cs |
| Customers · ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest.Reference string required. CustomerResponse.Customer required; Customer.Id int?. B RawError. No pages. | map/operations/Customers.md; Models/CustomerResponse.cs; Models/Customer.cs |
| Customers · CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest.Body optional MaxioAdvancedBilling.Models.CreateCustomerRequest (needed for acceptance): Customer (customer) required CreateCustomer, FirstName (first_name), LastName (last_name), Email (email) required strings, Reference (reference) string?. CustomerResponse.Customer.Id. A: CreateCustomerError.TryGetCustomerErrorResponseModel 422, raw fallback. No key. No pages. | map/operations/Customers.md; Models/CreateCustomerRequest.cs; Models/CreateCustomer.cs; Api/Customers.cs |
| Subscriptions · FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest.Reference string?; SubscriptionResponse.Subscription nullable: Id, State, ProductPriceInCents, NextAssessmentAt, CurrentPeriodEndsAt, Product, Customer, Reference, Currency. A: FindSubscriptionError.TryGetNoContent 404, raw fallback. No pages. | map/operations/Subscriptions.md; Models/SubscriptionResponse.cs; Models/Subscription.cs |
| Subscriptions · CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest.Body optional MaxioAdvancedBilling.Models.CreateSubscriptionRequest (needed for acceptance): Subscription (subscription) required CreateSubscription, ProductHandle (product_handle), CustomerId (customer_id), Reference (reference), PaymentCollectionMethod (payment_collection_method); strings except CustomerId int? and PaymentCollectionMethod MaxioAdvancedBilling.Models.Enums.CollectionMethod?. The collection method is Remittance. Returns SubscriptionResponse.Subscription as above. A: CreateSubscriptionError.TryGetErrorListResponseModel 422, raw fallback. No key. No pages. | map/operations/Subscriptions.md; Models/CreateSubscription.cs; Api/Subscriptions.cs |
| Subscriptions · ListSubscriptions(ListSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | MaxioAdvancedBilling.Requests.Subscriptions.ListSubscriptionsRequest: CustomerId int?, Page int, PerPage int. Returns list of SubscriptionResponse. B RawError. Manual pages. | map/operations/Subscriptions.md; Requests/Subscriptions/ListSubscriptionsRequest.cs |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Requested product handle must be in the current configured family and not archived | CreateSubscription ← ListProductsForProductFamily | Subscribe before claim/write |
| Customer ID belongs to authenticated user | CreateSubscription ← ReadCustomerByReference/CreateCustomer | customer claim/reference lookup |

Enums: MaxioAdvancedBilling.Models.Enums.CollectionMethod automatic/remittance/prepaid/invoice (Models/Enums/CollectionMethod.cs); MaxioAdvancedBilling.Models.Enums.IntervalUnit day/month; MaxioAdvancedBilling.Models.Enums.SubscriptionState is an open string enum, including active, pending and canceled. Preserve unknown values.
Client: MaxioAdvancedBilling.MaxioAdvancedBillingClient, BasicAuthCredentials username API key and password x. Production/Us site template or BaseUrl override. SDK has Us and Eu, no sandbox selector; sandbox site credentials select target. Ebb group exists but is not used.

## 3. Trap notes
- Client lifetime, timeout and server overrides can change the target and budget. MUST load maxio-advanced-billing:dotnet-client-initialization and maxio-advanced-billing:dotnet-configuration-resilience.
- Credential setup can defer a deployment fault until a request. MUST load maxio-advanced-billing:dotnet-authentication.
- Request records, envelopes and open enums can cause invalid calls or incorrect projections. MUST load maxio-advanced-billing:dotnet-calling-endpoints and maxio-advanced-billing:dotnet-models.
- Error shapes and deserialization failures differ. MUST load maxio-advanced-billing:dotnet-error-handling.
- A fake must exercise the SDK transport rather than assume controller interfaces. MUST load maxio-advanced-billing:dotnet-testing.

## 4. REQUIRED READING
- maxio-advanced-billing:dotnet-client-initialization · client setup
- maxio-advanced-billing:dotnet-authentication · credentials
- maxio-advanced-billing:dotnet-calling-endpoints · SDK calls
- maxio-advanced-billing:dotnet-models · models
- maxio-advanced-billing:dotnet-error-handling · error boundary
- maxio-advanced-billing:dotnet-configuration-resilience · retries, paging, logging
- maxio-advanced-billing:dotnet-testing · tests

A body that does not match its declared type — a drifted or malformed **2xx** response (a missing required member) or a **non-2xx** body that does not match its operation's generated {Operation}Error shape — surfaces as ResponseDeserializationException, an ApiException that keeps the HTTP status and names the target type but is **not** an ApiException<TError>; a catch ladder that handles only ApiException<TError> lets it escape, so it must also catch ResponseDeserializationException (or ApiException).

## 5. PRODUCTION READINESS
| Concern | Decision |
| --- | --- |
| Credentials | Bind Maxio section and fail at startup for missing key, subdomain, or family; BaseUrl may replace subdomain. |
| Secret rotation | Configuration/user-secrets; singleton captures credentials at resolution; restart to rotate. |
| Timeout | 10 seconds per attempt, retries disabled; a linked 30 second boundary limits each logical request. |
| Retry ownership | Disable SDK retries for all operations; never resend writes automatically. |
| Idempotency | Neither create operation exposes a caller key. Customer has unique reference; subscription reference is used for reconciliation, with a database claim before each write. |
| Observability | Log failure class/status without sensitive payload; no provider correlation field is assumed. |
| Sensitive data | Customer includes email and name; explicitly set logger factory, disable bodies and headers. No form bodies. |
| Environment | Production group Us with configured sandbox site, or verbatim BaseUrl. SDK also declares Eu and Ebb; neither is used. There is no sandbox enum. |
| Duplicate prevention | Durable SQL primary key claims; in-memory mode is limited to process lifetime as requested. |
| Partial results | Capped paged lists report truncation; a truncated plan list cannot authorize a subscription. |
| Unknown outcomes | Mark claim unknown before network write; look up reference in catch and on subsequent recovery; never blindly resend an uncertain write. |

### DUPLICATE CLAIMS
| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| CreateCustomer | Identity database claim row | Primary key | BillingService.Claim catches DbUpdateException or in-memory duplicate exception | BillingService.Claim → BillingService.EnsureCustomer |
| CreateSubscription | Identity database claim row | Primary key | BillingService.Claim catches DbUpdateException or in-memory duplicate exception | BillingService.Claim → BillingService.Subscribe |

### PAGED READS
| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| ListProductsForProductFamily | 10 pages of 200 | truncated field; subscription writes refuse truncated catalog | BillingService.Plans |
| ListSubscriptions | 10 pages of 200 | truncated field | BillingService.Mine |

### UNKNOWN OUTCOMES
| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| CreateCustomer | ReadCustomerByReference | customer claim reference | BillingService.EnsureCustomer → ReconcileCustomer; BillingRecoveryService → BillingService.Recover | BillingRecoveryTests.ConnectionLostAfterProviderWriteIsReconciledWithoutASecondWrite |
| CreateSubscription | FindSubscription | subscription claim reference | BillingService.Subscribe → ReconcileSubscription; BillingRecoveryService → BillingService.Recover | BillingRecoveryTests.ConnectionLostAfterProviderWriteIsReconciledWithoutASecondWrite and UnresolvedSubscriptionWriteIsNotSentAgain |

## 6. Assumptions & Blockers
In-memory database is non-durable as specified by the task. The app uses one claim per user and plan; repeated subscription requests for that plan return the existing subscription. Customer first/last names are unavailable on ApplicationUser; use non-sensitive fixed labels and the user's stored email. A reference lookup that cannot settle an ambiguous write remains unknown and must never be resent automatically. BillingService.Subscribe uses remittance for card-free billing; sites must support that collection method. SDK source is supplied by the plugin and must remain outside the repository; builds require that plugin's project reference.

## 7. Source labels
All source paths above are relative to the plugin's sdk/dotnet root. SDK contracts are from the map and named SDK source. Application choices are recorded in sections 1, 5 and 6.

