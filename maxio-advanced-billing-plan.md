# Subscription billing · Maxio Advanced Billing

## 1. Scope & sequence

1. Bind and validate PublicApi settings, register the plugin client and add EF claims.
2. Browse with ListProductsForProductFamily. Validate the requested plan against the same list.
3. Resolve the JWT shopper. ReadCustomerByReference, then CreateCustomer if absent.
4. ListCustomerSubscriptions, then CreateSubscription if absent. Reuse the reads for account display and recovery.
5. Test JWT endpoints, duplicate races, lost responses and the sandbox flow.

Follow MinimalApi.Endpoint registration in src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs, Identity storage in src/Infrastructure/Identity/AppIdentityDbContext.cs and JWT creation in src/Infrastructure/Identity/IdentityTokenClaimService.cs.

## 2. CONTRACT SHEET

Signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Paths below are relative to sdk/dotnet. Under src/MaxioAdvancedBilling, Requests/<controller>, Models, Models/Enums and Errors correspond to MaxioAdvancedBilling.Requests.<controller>, MaxioAdvancedBilling.Models, MaxioAdvancedBilling.Models.Enums and MaxioAdvancedBilling.Errors respectively. Each type names its own .cs file. ! means required, ? optional. All methods return Task of the response shown. Case B and A fallback use Core.ErrorResponse.RawError (StatusCode, ReadAsBytes, ReadAsString, ReadAsJson<T>). All A errors support TryGetRawError.

| Controller | Signature | Request members | Body fields | Response | Error | Pages | Source |
|---|---|---|---|---|---|---|---|
| ProductFamilies | ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | ProductFamilyId string! (handle: prefix), Page int=1, PerPage int=20 max 200, IncludeArchived bool? | none | IReadOnlyList<ProductResponse> → Product(product) Product! | A ListProductsForProductFamilyError.TryGetString string 404 | manual, empty end | map/operations/ProductFamilies.md, Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs |
| Customers | ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Reference string! | none | CustomerResponse → Customer(customer) Customer! | B | none | map/operations/Customers.md |
| Customers | CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Body CreateCustomerRequest? | Customer(customer) CreateCustomer! → FirstName(first_name), LastName(last_name), Email(email) string!, Reference(reference) string? unique. Omit address, tax identifiers and locale | CustomerResponse as above | A CreateCustomerError.TryGetCustomerErrorResponseModel CustomerErrorResponseModel 422 | none | map/operations/Customers.md, Api/Customers.cs, Models/CreateCustomer.cs |
| Customers | ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | CustomerId int! | none | IReadOnlyList<SubscriptionResponse> → Subscription(subscription) Subscription? | B | none, lists all for customer | map/operations/Customers.md, Api/Customers.cs |
| Subscriptions | CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Body CreateSubscriptionRequest? | Subscription(subscription) CreateSubscription! → ProductHandle(product_handle) string?, CustomerId(customer_id) int?, Reference(reference) string?, PaymentCollectionMethod(payment_collection_method) CollectionMethod? set to Remittance. First two satisfy product/customer requirements. Omit product ID, customer reference/attributes, price overrides and payment profile | SubscriptionResponse as above | A CreateSubscriptionError.TryGetErrorListResponseModel ErrorListResponseModel 422 | none | map/operations/Subscriptions.md, Api/Subscriptions.cs, Models/CreateSubscription.cs |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
|---|---|---|
| Requested handle must appear among available family products | CreateSubscription ← ListProductsForProductFamily | SubscriptionService.SubscribeAsync before either write |

| Model | Inner properties (all optional) | Source |
|---|---|---|
| Product | Handle(handle), Name(name) string, PriceInCents(price_in_cents) long, Interval(interval) int, IntervalUnit(interval_unit) IntervalUnit, ArchivedAt(archived_at) DateTimeOffset, ProductFamily(product_family) ProductFamily with Handle(handle) string and ArchivedAt(archived_at) DateTimeOffset | Models/Product.cs, Models/ProductFamily.cs |
| Customer | Id(id) int, Reference(reference) string | Models/Customer.cs |
| Subscription | Id(id) int, Reference(reference), Currency(currency) string, Customer(customer) Customer, Product(product) Product, ProductPriceInCents(product_price_in_cents) long for subscribed version, State(state) SubscriptionState, NextAssessmentAt(next_assessment_at) DateTimeOffset for next attempt | Models/Subscription.cs |

| Open string enum | Wire values (preserve new values) | Source |
|---|---|---|
| CollectionMethod | automatic, remittance, prepaid, invoice | Models/Enums/CollectionMethod.cs |
| IntervalUnit | day, month | Models/Enums/IntervalUnit.cs |
| SubscriptionState | pending, failed_to_create, trialing, assessing, active, soft_failure, past_due, suspended, canceled, expired, paused, unpaid, trial_ended, on_hold, awaiting_signup | Models/Enums/SubscriptionState.cs |

sdk-map.md specifies MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBillingClientOptions), BasicAuth via Core.Authentication.Basic.BasicAuthCredentials (Username API key, Password literal x), Server.Production.Us.Site or BaseUrl. See row 8 below.

## 3. Trap notes

- Step 1 client lifetime and server selection can route requests incorrectly. MUST load dotnet-client-initialization
- Step 1 missing credentials can surface late. MUST load dotnet-authentication
- Steps 1–4 time budgets, paging and unsafe retries affect correctness. MUST load dotnet-configuration-resilience
- Steps 2–4 request construction can lose inputs. MUST load dotnet-calling-endpoints
- Steps 2–4 null envelopes and enum evolution affect projections. MUST load dotnet-models
- Steps 2–4 error shape drift can hide completed writes. MUST load dotnet-error-handling
- Step 5 transport simulation can miss serialization faults. MUST load dotnet-testing

## 4. REQUIRED READING

- maxio-advanced-billing:dotnet-getting-started · contracts and installation
- maxio-advanced-billing:dotnet-client-initialization · 1
- maxio-advanced-billing:dotnet-authentication · 1
- maxio-advanced-billing:dotnet-configuration-resilience · 1–4
- maxio-advanced-billing:dotnet-calling-endpoints · 2–4
- maxio-advanced-billing:dotnet-models · 2–4
- maxio-advanced-billing:dotnet-error-handling · 2–4
- maxio-advanced-billing:dotnet-testing · 5

a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Decision |
|---|---|
|1| Validate Maxio:ApiKey, Maxio:ProductFamilyHandle and Maxio:Subdomain (unless Maxio:BaseUrl supplied) at startup. Protocol password fixed per map. |
|2| Development user-secrets and IConfiguration. Singleton builds options once on first resolution. Restart to rotate. |
|3| Linked cancellation bounds normal work at 30 seconds, plus at most 5 seconds for independent write recovery. 8 seconds per attempt. |
|4| No SDK retries on POST. Allow one GET retry. |
|5| Neither write has a caller idempotency key. Use deterministic references and claim before creation, reconcile as below. |
|6| Warning for provider failure with operation, status and local trace. No documented correlation ID on these error models. |
|7| Explicit silent logger factory, request bodies disabled. JSON only, no sensitive form fields. |
|8| Production group Us https://{site}.chargify.com (default) or Eu https://{site}.ebilling.maxio.com. Ebb both https://events.chargify.com/{site} unused. No sandbox enum. Use supplied sandbox site on Us, configured base override for other targets. |
|9| Primary keys in Identity DB arbitrate concurrent writes. Use persistent SQL in deployment. |
|10| Fail closed with an error if a catalog traversal exceeds its bound. |
|11| Re-read immediately after uncertain writes. Keep unresolved claims for ten minutes. Before taking over an expired claim, require a fresh negative lookup and optimistic concurrency check. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
|---|---|---|---|---|
| CreateCustomer | Identity billing claim per site and user | EF primary key | claim insert catches duplicate ArgumentException in memory or SQL DbUpdateException, verifies competing row | BillingWrites.TryClaimAsync → SubscriptionService.CreateCustomerAsync → client.Customers.CreateCustomer |
| CreateSubscription | Identity billing claim per site, user and plan | EF primary key | same insert catch | BillingWrites.TryClaimAsync → SubscriptionService.CreateSubscriptionAsync → client.Subscriptions.CreateSubscription |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
|---|---|---|---|
| ListProductsForProductFamily | 50 pages | HTTP 502 ProblemDetails, no partial plans | SubscriptionService.PlansAsync throws InvalidBillingResponseException, mapped by SubscriptionEndpoints.ExecuteAsync |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
|---|---|---|---|---|
| CreateCustomer | ReadCustomerByReference | deterministic shopper reference | BillingWrites.EnsureAsync catch → SubscriptionService.FindCustomerAsync | SubscriptionTests.ReconcilesLostCustomerAndSubscriptionResponsesWithoutResending |
| CreateSubscription | ListCustomerSubscriptions | customer ID, subscription reference and plan | BillingWrites.EnsureAsync catch → SubscriptionService.FindEnrollmentAsync | SubscriptionTests.ReconcilesLostCustomerAndSubscriptionResponsesWithoutResending |

## 6. Assumptions & Blockers

- SubscriptionService.ShopperAsync resolves the JWT user ID (legacy tokens use name). CreateCustomerAsync uses the stored email and neutral eShop Shopper name because Identity lacks names.
- SubscriptionService.SubscribeAsync accepts an explicit planHandle and reuses one enrollment per user and plan. CreateSubscriptionAsync uses remittance for card-free billing. Automatic collection was refused by the sandbox for an outstanding balance.
- Verified in the sandbox · Only a 404 on the reference lookup counts as missing. Reject inconsistent returned identities. Preserve a null next assessment where no date is scheduled.
- No blockers. In-memory claims are transient.

## 7. Source labels

Operation rows cite plugin-relative map pages and declaring files. Application decisions are identified in section 6.
