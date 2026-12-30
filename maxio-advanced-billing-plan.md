# Maxio Advanced Billing implementation plan

## 1. Scope & sequence

| Step | Work | Repository pattern |
|---|---|---|
| 1 | Configure the plugin project, client and startup validation | Service registration in src/PublicApi/Program.cs |
| 2 | ListProducts for browsing and selection | Bearer endpoint in src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs |
| 3 | ReadCustomerByReference, CreateCustomer, ListCustomerSubscriptions, CreateSubscription | Identity persistence in src/Infrastructure/Identity/AppIdentityDbContext.cs |
| 4 | ReadCustomerByReference and ListCustomerSubscriptions for the account | User resolution in src/Infrastructure/Identity/IdentityTokenClaimService.cs |
| 5 | Test the three endpoints and exercise sandbox signup | Hosted tests in tests/PublicApiIntegrationTests/ProgramTest.cs |

## 2. CONTRACT SHEET

Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Source root is plugin sdk/dotnet/. Below, M = MaxioAdvancedBilling.Models, E = MaxioAdvancedBilling.Errors, R = MaxioAdvancedBilling.Requests, C = MaxioAdvancedBilling.Core. RequestOptions is C.RequestOptions. A means C.Exceptions.ApiException of E.<operation>Error with TryGetRawError(out C.ErrorResponse.RawError?) fallback. B means C.Exceptions.ApiException of C.ErrorResponse.RawError with StatusCode and ReadAsBytes, ReadAsString, ReadAsJson<T>. All operations require BasicAuth. ? denotes optional or nullable.

| Controller | Signature | Request members used | Body | Result | Error | Paging | Source |
|---|---|---|---|---|---|---|---|
| Products | ListProducts(ListProductsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | R.Products.ListProductsRequest Page int default 1, PerPage int default 20 max 200, IncludeArchived bool? | — | IReadOnlyList<M.ProductResponse>, Product (product) M.Product required | B | manual page | map/operations/Products.md, Requests/Products/ListProductsRequest.cs |
| Customers | ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | R.Customers.ReadCustomerByReferenceRequest Reference string required | — | M.CustomerResponse, Customer (customer) M.Customer required | B | — | map/operations/Customers.md |
| Customers | CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | R.Customers.CreateCustomerOperationRequest Body M.CreateCustomerRequest? | Customer (customer) M.CreateCustomer required, FirstName (first_name), LastName (last_name), Email (email) required strings, Reference (reference) string? unique. Omit addresses and tax identifiers | M.CustomerResponse as above | A 422 TryGetCustomerErrorResponseModel(out M.CustomerErrorResponseModel?) Errors (errors) M.AnyOf.ErrorsCustomerErrorResponse? | — | map/operations/Customers.md, Api/Customers.cs, Models/CreateCustomer.cs |
| Customers | ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | R.Customers.ListCustomerSubscriptionsRequest CustomerId int required | — | IReadOnlyList<M.SubscriptionResponse>, Subscription (subscription) M.Subscription? | B | all for customer | map/operations/Customers.md, Api/Customers.cs |
| Subscriptions | CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | R.Subscriptions.CreateSubscriptionOperationRequest Body M.CreateSubscriptionRequest? | Subscription (subscription) M.CreateSubscription required, ProductHandle (product_handle) string?, CustomerId (customer_id) int?, Reference (reference) string?. Use handle and existing customer ID, omit alternate ID, attributes, price point, payment profile and components | M.SubscriptionResponse as above | A 422 TryGetErrorListResponseModel(out M.ErrorListResponseModel?) Errors (errors) IReadOnlyList<string> required | — | map/operations/Subscriptions.md, Api/Subscriptions.cs, Models/CreateSubscription.cs |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
|---|---|---|
| Exact handle must be in the offered active, cardless family catalog | CreateSubscription ← ListProducts | SubscriptionService.SubscribeAsync before either write |
| Customer ID belongs to the JWT account | CreateSubscription ← ReadCustomerByReference or CreateCustomer | MaxioBilling.CustomerId before subscription lookup or creation |

| Model | Members and wire names | Source |
|---|---|---|
| M.Product | Handle (handle), Name (name) string?, PriceInCents (price_in_cents) long?, Interval (interval) int?, IntervalUnit (interval_unit) M.Enums.IntervalUnit?, ArchivedAt (archived_at) DateTimeOffset?, RequireCreditCard (require_credit_card), RequireBillingAddress (require_billing_address), RequireShippingAddress (require_shipping_address) bool?, ProductFamily (product_family) M.ProductFamily? | Models/Product.cs |
| M.ProductFamily | Handle (handle) string?, ArchivedAt (archived_at) DateTimeOffset? | Models/ProductFamily.cs |
| M.Customer | Id (id) int?, Reference (reference) string? | Models/Customer.cs |
| M.Subscription | Id (id) int?, Customer (customer) M.Customer?, Product (product) M.Product?, State (state) M.Enums.SubscriptionState?, Currency (currency), Reference (reference) string?, ProductPriceInCents (product_price_in_cents) long? for subscribed price, NextAssessmentAt (next_assessment_at) DateTimeOffset? | Models/Subscription.cs |
| M.Enums.IntervalUnit | Day/day, Month/month | Models/Enums/IntervalUnit.cs |
| M.Enums.SubscriptionState | Pending/pending, FailedToCreate/failed_to_create, Trialing/trialing, Assessing/assessing, Active/active, SoftFailure/soft_failure, PastDue/past_due, Suspended/suspended, Canceled/canceled, Expired/expired, Paused/paused, Unpaid/unpaid, TrialEnded/trial_ended, OnHold/on_hold, AwaitingSignup/awaiting_signup. Preserve open values | Models/Enums/SubscriptionState.cs |
| Client | MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions), BasicAuth = C.Authentication.Basic.BasicAuthCredentials Username API key, Password x. Server.Production.Us.Site defaults to subdomain placeholder, BaseUrl overrides. | sdk-map.md |
| M.CreateSubscription | PaymentCollectionMethod (payment_collection_method) M.Enums.CollectionMethod? set to Remittance for cardless signup. Sandbox rejected automatic collection on the first balance. | Models/CreateSubscription.cs |
| M.Enums.CollectionMethod | Automatic/automatic, Remittance/remittance, Prepaid/prepaid, Invoice/invoice (legacy) | Models/Enums/CollectionMethod.cs |
| Lookup miss | Treat only an actual 404 as absence, fail closed on malformed success | map/operations/Customers.md, sandbox verified |

## 3. Trap notes

- 1 Client lifetime and HTTP timeouts can undermine resilience. MUST load dotnet-client-initialization
- 1 Credential precedence can select the wrong account. MUST load dotnet-authentication
- 1 Retry behavior and diagnostic defaults can duplicate writes or expose data. MUST load dotnet-configuration-resilience
- 2 Request shapes and paging can lose products. MUST load dotnet-calling-endpoints
- 2-4 Null fields and unknown enums can misrepresent billing. MUST load dotnet-models
- 3-4 Unexpected error bodies can escape the billing boundary. MUST load dotnet-error-handling
- 5 Mocking the wrong layer misses serialization failures. MUST load dotnet-testing

## 4. REQUIRED READING

- maxio-advanced-billing:dotnet-getting-started — 1–5 SDK map
- maxio-advanced-billing:dotnet-client-initialization — 1 DI
- maxio-advanced-billing:dotnet-authentication — 1 credentials
- maxio-advanced-billing:dotnet-configuration-resilience — 1–4 transport
- maxio-advanced-billing:dotnet-calling-endpoints — 2–4 requests
- maxio-advanced-billing:dotnet-models — 2–4 mapping
- maxio-advanced-billing:dotnet-error-handling — 2–4 boundary
- maxio-advanced-billing:dotnet-testing — 5 tests

a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
|---|---|---|
| 1 | Fail fast | Bind Maxio section. Reject blank ApiKey, ProductFamilyHandle, missing or invalid Subdomain without BaseUrl, invalid override at startup. Fixed Basic password per map. |
| 2 | Rotation | Development user-secrets, deployment configuration, singleton captures options on first resolution. Restart to rotate. |
| 3 | Budget | Linked 30s operation deadline including reconciliation, 6s attempts. |
| 4 | Retry | One retry on GET, MaxRetries = 0 per POST. |
| 5 | Idempotency | Neither write has a caller key. Reserve locally and reconcile by reference and owned plan. |
| 6 | Observability | Log safe error category and status at warning, local trace for correlation. Declared errors have no correlation member. |
| 7 | Sensitive data | Explicit null logger factory and body logging off. JSON only, no form keys. |
| 8 | Environment | Production Us (default) https://{site}.chargify.com or Eu https://{site}.ebilling.maxio.com. Ebb both https://events.chargify.com/{site} unused. No sandbox enum. Use Production Us with sandbox credentials and site here, configured BaseUrl for overrides including other hosts. |
| 9 | Concurrency | Identity database primary key claims below. |
| 10 | Partial | Reject incomplete catalog with 502. |
| 11 | Unknown | Re-read immediately. BillingReconciliation checks unresolved claims each minute and releases them only after 15 minutes and a successful read showing absence. |
| 12 | Missing local | Always start account reads at customer reference, then list from provider. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
|---|---|---|---|---|
| CreateCustomer | Identity DB, site and user | primary key | claim insert catches SQL duplicate or memory ArgumentException | SubscriptionService.TryClaimAsync → MaxioBilling.CreateCustomerAsync |
| CreateSubscription | Identity DB, site, user and plan | primary key | claim insert catches SQL duplicate or memory ArgumentException | SubscriptionService.TryClaimAsync → MaxioBilling.CreateSubscriptionAsync |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
|---|---|---|---|
| ListProducts | 50 pages of 200 | 502 problem instead of partial list | MaxioBilling.ListPlansAsync → BillingEndpoint.RunAsync |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
|---|---|---|---|---|
| CreateCustomer | ReadCustomerByReference | Identity ID | SubscriptionService.EnsureAsync catch → MaxioBilling.FindCustomerAsync, then SubscriptionService.ReconcileAsync if pending | SubscriptionTests.ReconcilesLostCustomerAndSubscriptionResponsesWithoutResending |
| CreateSubscription | ListCustomerSubscriptions | Owned customer and selected product handle | SubscriptionService.EnsureAsync catch → MaxioBilling.ListSubscriptionsAsync, then SubscriptionService.ReconcileAsync if pending | SubscriptionTests.ReconcilesLostCustomerAndSubscriptionResponsesWithoutResending |

## 6. Assumptions & blockers

- SubscriptionService.SubscribeAsync requires an explicit handle and returns the existing enrollment for that shopper and plan, regardless of state. Lifecycle actions are outside signup.
- MaxioBilling.CreateCustomerAsync supplies the account email and the display name eShop Shopper because Identity stores no personal names.
- No blockers. In-memory identity and claims reset on process restart. SQL deployments use the existing Identity migration pipeline.

## 7. Source labels

Operation and shape paths use the plugin map relative to sdk/dotnet/ or its src/MaxioAdvancedBilling directory. UNVERIFIED marks live behavior to handle defensively.
