# Maxio Advanced Billing integration

## 1. Scope & sequence

| Step | Work | Exemplar |
|---|---|---|
| 1 | PublicApi configuration, DI and JWT | src/PublicApi/Program.cs |
| 2 | EF claims and migration | src/Infrastructure/Data/CatalogContext.cs |
| 3 | ListProducts for browsing and selection | src/PublicApi/CatalogItemEndpoints/CatalogItemListPagedEndpoint.cs |
| 4 | ReadCustomerByReference, CreateCustomer, ListCustomerSubscriptions, CreateSubscription | src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs |
| 5 | Account reads via ReadCustomerByReference and ListCustomerSubscriptions, HTTP tests and sandbox | tests/FunctionalTests/PublicApi/ApiTestFixture.cs |

## 2. CONTRACT SHEET

Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Namespace prefixes below expand to MaxioAdvancedBilling.Requests (R), MaxioAdvancedBilling.Models (M), MaxioAdvancedBilling.Errors (E), MaxioAdvancedBilling.Core.ErrorResponse (ER) and MaxioAdvancedBilling.Core.Exceptions (EX). Signatures use the map's local spellings. All returns are tasks. ? denotes optional, ! required. Case B is EX.ApiException<ER.RawError> with StatusCode, ReadAsBytes, ReadAsString, ReadAsJson<T>. Case A is EX.ApiException<E.…> with the indicated 422 accessor and TryGetRawError(out ER.RawError?) fallback.

| Controller | Method signature | Request | Body | Response | Error | Paging | Source |
|---|---|---|---|---|---|---|---|
| Products | ListProducts(ListProductsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | R.Products.ListProductsRequest Page:int=1, PerPage:int=20 (max 200), IncludeArchived:bool? | none | IReadOnlyList<M.ProductResponse>, Product(product):M.Product! | B | manual | map/operations/Products.md, Requests/Products/ListProductsRequest.cs |
| Customers | ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | R.Customers.ReadCustomerByReferenceRequest Reference:string! | none | M.CustomerResponse Customer(customer):M.Customer! | B | none | map/operations/Customers.md |
| Customers | CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | R.Customers.CreateCustomerOperationRequest Body:M.CreateCustomerRequest? | Customer(customer):M.CreateCustomer! FirstName(first_name), LastName(last_name), Email(email):string!, Reference(reference):string? unique. Omit country, state, locale, tax identifiers | M.CustomerResponse as above | A E.CreateCustomerError.TryGetCustomerErrorResponseModel(out M.CustomerErrorResponseModel?) | none | map/operations/Customers.md, Api/Customers.cs, Models/CreateCustomer.cs |
| Customers | ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | R.Customers.ListCustomerSubscriptionsRequest CustomerId:int! | none | IReadOnlyList<M.SubscriptionResponse> Subscription(subscription):M.Subscription? | B | all for customer | map/operations/Customers.md, Api/Customers.cs |
| Subscriptions | CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | R.Subscriptions.CreateSubscriptionOperationRequest Body:M.CreateSubscriptionRequest? | Subscription(subscription):M.CreateSubscription! ProductHandle(product_handle):string?, CustomerId(customer_id):int?, PaymentCollectionMethod(payment_collection_method):M.Enums.CollectionMethod? set to Remittance, Reference(reference):string?. Omit alternate IDs, customer attributes, payment profile, custom pricing and price point | M.SubscriptionResponse as above | A E.CreateSubscriptionError.TryGetErrorListResponseModel(out M.ErrorListResponseModel?) | none | map/operations/Subscriptions.md, Api/Subscriptions.cs, Models/CreateSubscription.cs |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
|---|---|---|
| Selected handle belongs to the offered non-archived products in the configured active family | CreateSubscription ← ListProducts | SubscribeAsync before any create |
| Customer ID belongs to authenticated account reference | CreateSubscription ← ReadCustomerByReference or CreateCustomer | Customer ID validation before listing or enrolling |

| Shape | Fields used | Source |
|---|---|---|
| M.Product | Handle(handle), Name(name):string?, PriceInCents(price_in_cents):long?, Interval(interval):int?, IntervalUnit(interval_unit):M.Enums.IntervalUnit?, RequireCreditCard(require_credit_card):bool?, ArchivedAt(archived_at):DateTimeOffset?, ProductFamily(product_family):M.ProductFamily? with Handle(handle):string?, ArchivedAt(archived_at):DateTimeOffset? | Models/Product.cs, Models/ProductFamily.cs |
| M.Customer | Id(id):int?, Reference(reference):string? | Models/Customer.cs |
| M.Subscription | Id(id):int?, State(state):M.Enums.SubscriptionState?, NextAssessmentAt(next_assessment_at), CurrentPeriodEndsAt(current_period_ends_at):DateTimeOffset?, Product(product):M.Product?, Customer(customer):M.Customer?, Currency(currency), Reference(reference):string? | Models/Subscription.cs |
| M.Enums.CollectionMethod | Automatic/automatic, Remittance/remittance, Prepaid/prepaid, Invoice/invoice | Models/Enums/CollectionMethod.cs |
| M.Enums.IntervalUnit | Day/day, Month/month | Models/Enums/IntervalUnit.cs |
| M.Enums.SubscriptionState | Pending/pending, FailedToCreate/failed_to_create, Trialing/trialing, Assessing/assessing, Active/active, SoftFailure/soft_failure, PastDue/past_due, Suspended/suspended, Canceled/canceled, Expired/expired, Paused/paused, Unpaid/unpaid, TrialEnded/trial_ended, OnHold/on_hold, AwaitingSignup/awaiting_signup | Models/Enums/SubscriptionState.cs |
| Client | MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions). BasicAuth = MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials with API key username and literal x password. Server.Production.Us.Site or BaseUrl | sdk-map.md |
| Lookup miss | Only 404 denotes absence, verified in sandbox. Fail closed on other errors or invalid identity | Api/Customers.cs |

## 3. Trap notes

- Step 1 client lifetime and logger selection can expose PII. **MUST load dotnet-client-initialization**
- Step 1 credential precedence can target the wrong account. **MUST load dotnet-authentication**
- Step 3 pagination and timeout scope can silently lose plans or exceed the budget. **MUST load dotnet-configuration-resilience**
- Step 4 request options can resend an enrollment. **MUST load dotnet-calling-endpoints**
- Step 4 nullable envelopes and open states can break confirmation. **MUST load dotnet-models**
- Step 4 ambiguous errors can cause duplicates. **MUST load dotnet-error-handling**
- Step 5 mocks can miss wire-level failures. **MUST load dotnet-testing**

## 4. REQUIRED READING

| Skill | Step |
|---|---|
| maxio-advanced-billing:dotnet-getting-started | contracts and reference |
| maxio-advanced-billing:dotnet-client-initialization | 1 |
| maxio-advanced-billing:dotnet-authentication | 1 |
| maxio-advanced-billing:dotnet-configuration-resilience | 1,3,4 |
| maxio-advanced-billing:dotnet-calling-endpoints | 3–5 |
| maxio-advanced-billing:dotnet-models | 3–5 |
| maxio-advanced-billing:dotnet-error-handling | 3–5 |
| maxio-advanced-billing:dotnet-testing | 5 |

a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
|---|---|---|
| 1 | Fail fast | Validate Maxio:ApiKey and Maxio:ProductFamilyHandle plus Maxio:Subdomain unless Maxio:BaseUrl supplied on startup. Basic password fixed by SDK contract |
| 2 | Rotation | IConfiguration including development user-secrets. Singleton options captured on first client resolution. Restart after rotation |
| 3 | Budget | Linked 30s request deadline with a bounded 5s recovery window on ambiguous writes (35s maximum), 6s per attempt |
| 4 | Retry | One GET retry, both creates MaxRetries = 0 |
| 5 | Idempotency | Neither write has a request key. Deterministic references, claims and reconciliation below |
| 6 | Observability | Warning for upstream errors with operation, status and local trace ID. Error for unexpected failures. Neither typed body declares a correlation ID |
| 7 | PII | Explicit null logger factory, body logging off, JSON only, no form keys, never echo wire data or exception text |
| 8 | Environment | Production group Us https://{site}.chargify.com (default site placeholder subdomain), Eu https://{site}.ebilling.maxio.com. Ebb Us/Eu https://events.chargify.com/{site} unused. No sandbox enum. Use supplied sandbox site and key on Us, explicit BaseUrl for other hosts or fixtures |
| 9 | Concurrency | EF primary key before writes, see below |
| 10 | Partial reads | Fail closed with 502 at catalog cap |
| 11 | Unknown | Re-read immediately, preserve claim on uncertainty. Later requests consult provider again. Pending attempts may be reclaimed after five minutes with an EF concurrency token |
| 12 | Missing records | Always look up by account reference and list by verified customer ID even without local records |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
|---|---|---|---|---|
| CreateCustomer | CatalogContext billing claims by site and user | PK | TryClaimAsync catches SQL duplicate DbUpdateException or in-memory ArgumentException | BillingClaimStore.TryClaimAsync → MaxioSubscriptions.CreateCustomerAsync |
| CreateSubscription | CatalogContext billing claims by site, user and plan | PK | TryClaimAsync catches SQL duplicate DbUpdateException or in-memory ArgumentException | BillingClaimStore.TryClaimAsync → MaxioSubscriptions.EnrollAsync |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
|---|---|---|---|
| ListProducts | 50 pages of 200 | 502 problem, no partial list | MaxioSubscriptions.PlansAsync → SubscriptionEndpoint.RunAsync |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
|---|---|---|---|---|
| CreateCustomer | ReadCustomerByReference | account reference | MaxioSubscriptions.CreateOnceAsync catch → FindCustomerAsync | SubscriptionTests.RecoversBothWritesAfterLostResponses |
| CreateSubscription | ListCustomerSubscriptions | verified customer and plan handle | MaxioSubscriptions.CreateOnceAsync catch → ListAsync | SubscriptionTests.RecoversBothWritesAfterLostResponses |

## 6. Assumptions & Blockers

- MaxioSubscriptions.CreateCustomerAsync derives names from the email local part with Shopper as the last-name fallback. Identity has no profile names.
- MaxioSubscriptions.SubscribeAsync returns the existing state for a user and plan on replay. It does not cancel or reactivate plans. EnrollAsync selects remittance because the sandbox rejected automatic collection without a payment method.
- No planning blockers. In-memory claims last one run. SQL Server uses a migration.

## 7. Source labels

Paths are relative to the plugin's sdk/dotnet or its src/MaxioAdvancedBilling directory. UNVERIFIED identifies live-only behavior.
