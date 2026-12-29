# Maxio Advanced Billing integration

## 1. Scope & sequence

| Step | Operations and exemplar |
|---|---|
| 1 | Register settings per src/PublicApi/Program.cs and issue stable Identity ID per src/Infrastructure/Identity/IdentityTokenClaimService.cs |
| 2 | ListProducts for offers, ReadCustomerByReference and ListCustomerSubscriptions for live account reads |
| 3 | Reserve via src/Infrastructure/Data/CatalogContext.cs before CreateCustomer and CreateSubscription |
| 4 | JWT endpoints following src/PublicApi/AuthEndpoints/AuthenticateEndpoint.cs and tests following tests/PublicApiIntegrationTests/ProgramTest.cs |

## 2. CONTRACT SHEET

Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Paths relative to plugin sdk/dotnet and source src/MaxioAdvancedBilling. Namespace shorthand M = MaxioAdvancedBilling.Models, R = MaxioAdvancedBilling.Requests, E = MaxioAdvancedBilling.Errors, RequestOptions = MaxioAdvancedBilling.Core.RequestOptions, RawError = MaxioAdvancedBilling.Core.ErrorResponse.RawError. All results wrapped in Task. Case A includes TryGetRawError(out RawError?) fallback. Case B carries RawError.

| Controller | Signature | Record members used | Body | Response | Error | Paging | Source |
|---|---|---|---|---|---|---|---|
| Products | ListProducts(ListProductsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | R.Products.ListProductsRequest optional Page int, PerPage int, IncludeArchived bool? | none | IReadOnlyList<M.ProductResponse> required Product (product) M.Product | B | page from 1, default 20, max 200 | map/operations/Products.md, Requests/Products/ListProductsRequest.cs |
| Customers | ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | R.Customers.ReadCustomerByReferenceRequest required Reference string | none | M.CustomerResponse required Customer (customer) M.Customer | B | none | map/operations/Customers.md, Api/Customers.cs |
| Customers | CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | R.Customers.CreateCustomerOperationRequest optional Body M.CreateCustomerRequest? | required Customer (customer) M.CreateCustomer requires FirstName (first_name), LastName (last_name), Email (email) strings, optional unique Reference (reference) string?. Omit address, locale and tax identifiers | M.CustomerResponse as above | A E.CreateCustomerError 422 TryGetCustomerErrorResponseModel(out M.CustomerErrorResponseModel?) | none | map/operations/Customers.md, Models/CreateCustomer.cs, Api/Customers.cs |
| Customers | ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | R.Customers.ListCustomerSubscriptionsRequest required CustomerId int | none | IReadOnlyList<M.SubscriptionResponse> with Subscription (subscription) M.Subscription? | B | none | map/operations/Customers.md, Api/Customers.cs |
| Subscriptions | CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | R.Subscriptions.CreateSubscriptionOperationRequest optional Body M.CreateSubscriptionRequest? | required Subscription (subscription) M.CreateSubscription, optional ProductHandle (product_handle) string?, CustomerId (customer_id) int?, Reference (reference) string?, PaymentCollectionMethod (payment_collection_method) M.Enums.CollectionMethod?. Supply all four, using Remittance for signup without a payment profile. Omit product ID, price point, customer attributes, payment profile and components | M.SubscriptionResponse as above | A E.CreateSubscriptionError 422 TryGetErrorListResponseModel(out M.ErrorListResponseModel?) | none | map/operations/Subscriptions.md, Models/CreateSubscription.cs, Api/Subscriptions.cs |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
|---|---|---|
| Submitted productHandle belongs to configured family's offers | CreateSubscription ← ListProducts | SubscriptionService.SubscribeAsync before either write |
| Customer ID belongs to caller | CreateSubscription ← ReadCustomerByReference or CreateCustomer | SubscriptionService.SubscribeAsync before enrollment |

| Type | Optional fields and wire names | Source |
|---|---|---|
| M.Product | RequireCreditCard (require_credit_card) bool?, Handle (handle), Name (name) string?, PriceInCents (price_in_cents) long?, Interval (interval) int?, IntervalUnit (interval_unit) M.Enums.IntervalUnit?, ArchivedAt (archived_at) DateTimeOffset?, ProductFamily (product_family) M.ProductFamily? with Handle (handle) string?, ArchivedAt (archived_at) DateTimeOffset? | Models/Product.cs, Models/ProductFamily.cs |
| M.Customer | Id (id) int?, Reference (reference) string? | Models/Customer.cs |
| M.Subscription | Id (id) int?, Product (product) M.Product?, Customer (customer) M.Customer?, State (state) M.Enums.SubscriptionState?, Currency (currency) and Reference (reference) string?, NextAssessmentAt (next_assessment_at) DateTimeOffset?, ProductPriceInCents (product_price_in_cents) long? takes precedence over current product price | Models/Subscription.cs |
| M.Enums.CollectionMethod | Automatic=automatic, Remittance=remittance, Prepaid=prepaid, Invoice=invoice | Models/Enums/CollectionMethod.cs |
| M.Enums.IntervalUnit | Day=day, Month=month | Models/Enums/IntervalUnit.cs |
| M.Enums.SubscriptionState | Pending=pending, FailedToCreate=failed_to_create, Trialing=trialing, Assessing=assessing, Active=active, SoftFailure=soft_failure, PastDue=past_due, Suspended=suspended, Canceled=canceled, Expired=expired, Paused=paused, Unpaid=unpaid, TrialEnded=trial_ended, OnHold=on_hold, AwaitingSignup=awaiting_signup | Models/Enums/SubscriptionState.cs |
| MaxioAdvancedBilling.MaxioAdvancedBillingClient | HttpClient and MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions with BasicAuth MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials Username API key and Password x. Server.Production.Us.Site or BaseUrl | sdk-map.md, MaxioAdvancedBillingClientOptions.cs |

## 3. Trap notes

- Step 1, client lifetime can retain stale settings. MUST load maxio-advanced-billing:dotnet-client-initialization
- Step 1, missing credentials can break first checkout. MUST load maxio-advanced-billing:dotnet-authentication
- Step 2, misplaced cancellation abandons requests. MUST load maxio-advanced-billing:dotnet-calling-endpoints
- Step 2, null products can break projections. MUST load maxio-advanced-billing:dotnet-models
- Step 3, write retries can double bill. MUST load maxio-advanced-billing:dotnet-configuration-resilience
- Step 3, deserialization can mask a successful write. MUST load maxio-advanced-billing:dotnet-error-handling
- Step 4, inaccurate stubs can hide transport errors. MUST load maxio-advanced-billing:dotnet-testing

## 4. REQUIRED READING

- maxio-advanced-billing:dotnet-client-initialization · step 1
- maxio-advanced-billing:dotnet-authentication · step 1
- maxio-advanced-billing:dotnet-calling-endpoints · step 2
- maxio-advanced-billing:dotnet-models · step 2
- maxio-advanced-billing:dotnet-configuration-resilience · step 3
- maxio-advanced-billing:dotnet-error-handling · step 3
- maxio-advanced-billing:dotnet-testing · step 4

a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Decision |
|---|---|
| 1 | Validate Maxio:ApiKey and Maxio:ProductFamilyHandle on startup. Require Maxio:Subdomain unless Maxio:BaseUrl supplies destination. Password fixed by SDK contract. |
| 2 | Development user-secrets and deployment configuration, singleton options captured at first resolution. Restart for rotation. |
| 3 | Linked 30 second deadline for normal work, up to 8 extra seconds for independent recovery. 6 seconds per attempt. |
| 4 | One read retry, per-write MaxRetries = 0. |
| 5 | Neither request has a key. Reconcile by customer reference and that customer's subscriptions. |
| 6 | Warning on upstream failures with operation, trace and status, error on unexpected failures. Mapped bodies declare no correlation ID. |
| 7 | JSON personal data. Explicit null logger factory and LogRequestBody off. No form fields. |
| 8 | Production Us default https://{site}.chargify.com, Eu https://{site}.ebilling.maxio.com. Ebb unused, both https://events.chargify.com/{site}. No sandbox enum. Use isolated sandbox credentials for development, separate deployment configuration and optional Maxio:BaseUrl. |
| 9 | Catalog database primary keys enforce claims. |
| 10 | Plans indicate truncation. Reject unconfirmed selections. |
| 11 | Re-read in catch, retain unresolved claims to prevent resending. Later requests check provider first. |
| 12 | Resolve customer from Identity ID at provider before returning empty. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
|---|---|---|---|---|
| CreateCustomer | Catalog database per site and user | primary key | claim insertion catches DbUpdateException or in-memory ArgumentException | BillingWrites.TryReserveAsync → MaxioBilling.CreateCustomerAsync |
| CreateSubscription | Catalog database per site, user and plan | primary key | claim insertion catches DbUpdateException or in-memory ArgumentException | BillingWrites.TryReserveAsync → MaxioBilling.CreateSubscriptionAsync |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
|---|---|---|---|
| ListProducts | 50 pages of 200 | IsTruncated | MaxioBilling.PlansAsync |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
|---|---|---|---|---|
| CreateCustomer | ReadCustomerByReference | Identity ID | BillingWrites.EnsureAsync catch and ReconcileAsync | SubscriptionTests.RecoversLostResponseWithoutResending |
| CreateSubscription | ListCustomerSubscriptions | customer ID and plan handle | BillingWrites.EnsureAsync catch and ReconcileAsync | SubscriptionTests.RecoversLostResponseWithoutResending |

## 6. Assumptions & Blockers

- SubscriptionService.SubscribeAsync returns the existing subscription for the same user and product, regardless of state. Distinct plans can coexist. MaxioBilling.CreateCustomerAsync uses the email local part and Shopper because Identity lacks profile names.
- Sandbox verified customer lookup 404 as absent and remittance enrollment as active. Automatic collection refused an unpaid balance. Reject incomplete success envelopes, preserve null next dates and ignore productless subscriptions outside the plan catalog.
- No planning blockers.

## 7. Source labels

Sources above are plugin-relative. Sandbox observations supplement SDK contracts.
