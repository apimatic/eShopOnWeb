# Maxio Advanced Billing integration plan

## 1. Scope & sequence
1. Configure SDK, authenticate and resolve the configured family with `ListProductFamilies`; page `ListProductsForProductFamily` for offered products.
2. Claim customer and enrollment writes in the identity store; reconcile via `ReadCustomerByReference` and `FindSubscription`; create using `CreateCustomer` and `CreateSubscription`.
3. Read account subscriptions with `ListCustomerSubscriptions`; expose authenticated PublicApi routes and verify sandbox behavior.

## 2. CONTRACT SHEET
Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

| Controller · signature | Request and body used | Response read | Error · pagination | Source |
|---|---|---|---|---|
| ProductFamilies · ListProductFamilies(ListProductFamiliesRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest: no required fields | MaxioAdvancedBilling.Models.ProductFamilyResponse.ProductFamily: id, handle, archived_at | B RawError · none | sdk/dotnet/map/operations/ProductFamilies.md; Models/ProductFamily.cs |
| Sites · ReadSite(RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | No request record or body | MaxioAdvancedBilling.Models.SiteResponse.Site required: currency, relationship_invoicing_enabled, test | B RawError · none | sdk/dotnet/map/operations/Sites.md; Models/Site.cs; Models/SiteResponse.cs |
| ProductFamilies · ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest: ProductFamilyId string required; Page int, PerPage int | MaxioAdvancedBilling.Models.ProductResponse.Product required: id, handle, name, price_in_cents, interval, interval_unit, archived_at | A ListProductsForProductFamilyError.TryGetString(404), TryGetRawError · manual pages | sdk/dotnet/map/operations/ProductFamilies.md; Models/Product.cs |
| Customers · ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest.Reference string required | MaxioAdvancedBilling.Models.CustomerResponse.Customer required: id, reference | B RawError · none | sdk/dotnet/map/operations/Customers.md |
| Customers · CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest.Body; MaxioAdvancedBilling.Models.CreateCustomerRequest.Customer (customer) required; MaxioAdvancedBilling.Models.CreateCustomer.FirstName (first_name), LastName (last_name), Email (email) required; Reference (reference) optional | MaxioAdvancedBilling.Models.CustomerResponse.Customer required: id, reference | A CreateCustomerError.TryGetCustomerErrorResponseModel(422), TryGetRawError · none | sdk/dotnet/map/operations/Customers.md; Models/CreateCustomer.cs |
| Customers · ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest.CustomerId int required | MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription: id, state, product_price_in_cents, current_period_ends_at, product, reference, currency | B RawError · none | sdk/dotnet/map/operations/Customers.md; Models/Subscription.cs |
| Subscriptions · FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest.Reference string | MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription: id, customer, reference, product, price, state, dates | A FindSubscriptionError.TryGetNoContent(404), TryGetRawError · none | sdk/dotnet/map/operations/Subscriptions.md |
| Subscriptions · CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest.Body; MaxioAdvancedBilling.Models.CreateSubscriptionRequest.Subscription (subscription) required; MaxioAdvancedBilling.Models.CreateSubscription.ProductHandle (product_handle), CustomerId (customer_id), Reference (reference) optional in generated model but handle and customer required by endpoint semantics | MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription as above | A CreateSubscriptionError.TryGetErrorListResponseModel(422), TryGetRawError · none | sdk/dotnet/map/operations/Subscriptions.md; Models/CreateSubscription.cs |

### CROSS-OPERATION INVARIANTS
| Invariant | Operations | Enforced where |
|---|---|---|
| Chosen product handle must be one offered by the configured family | CreateSubscription ← ListProductsForProductFamily | Before CreateSubscription |

Enums: MaxioAdvancedBilling.Models.Enums.IntervalUnit wire values day, month; MaxioAdvancedBilling.Models.Enums.SubscriptionState is open: output its wire value. CollectionMethod.Remittance selects invoice collection on relationship-invoicing sites; CollectionMethod.Invoice is used on legacy sites. Automatic collection was rejected by the sandbox without a payment profile. SDK client constructor takes HttpClient and MaxioAdvancedBillingClientOptions; BasicAuth credentials username=ApiKey, password=x. Production/Us Site uses configured Subdomain; optional BaseUrl overrides Production/Us.BaseUrl verbatim. Source: sdk/dotnet/sdk-map.md, Models/Enums/IntervalUnit.cs, Models/Enums/SubscriptionState.cs, Models/Enums/CollectionMethod.cs.

## 3. Trap notes
- Client lifetime and authentication failures affect availability. MUST load maxio-advanced-billing:dotnet-client-initialization and maxio-advanced-billing:dotnet-authentication.
- Request records, wrappers, open enums and errors determine usable payloads. MUST load maxio-advanced-billing:dotnet-calling-endpoints, maxio-advanced-billing:dotnet-models, maxio-advanced-billing:dotnet-error-handling.
- Timeouts, retries, base URLs, paging and logging can change correctness or expose data. MUST load maxio-advanced-billing:dotnet-configuration-resilience.
- Simulating ambiguous writes requires appropriate transport stubs. MUST load maxio-advanced-billing:dotnet-testing.

## 4. REQUIRED READING
- maxio-advanced-billing:dotnet-client-initialization · client registration
- maxio-advanced-billing:dotnet-authentication · credentials
- maxio-advanced-billing:dotnet-calling-endpoints · calls
- maxio-advanced-billing:dotnet-models · payloads
- maxio-advanced-billing:dotnet-error-handling · boundary
- maxio-advanced-billing:dotnet-configuration-resilience · configuration and recovery
- maxio-advanced-billing:dotnet-testing · tests

A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS
| Concern | Decision |
|---|---|
| Credentials | Bind Maxio:ApiKey, Maxio:Subdomain, Maxio:ProductFamilyHandle, Maxio:BaseUrl; reject missing key, site, family at startup. |
| Sourcing and rotation | .NET configuration/user-secrets; singleton captures settings, rotation requires restart. |
| Timeout | 10 seconds per attempt, no automatic retries; one 30-second cancellation budget per HTTP request. |
| Write retry | Disabled for customer and subscription writes. |
| Idempotency | Neither operation has a caller-supplied key. Persist claims before writes, reconcile by references; never reissue an ambiguous write. |
| Observability | Log provider errors without payloads or credentials; expose generic error and correlation identifier. |
| Sensitive data | Personal details in customer creation; disable request-body logging, explicitly set logger factory and redact form keys. |
| Environment | Production group US and EU, Ebb group US and EU exist; this flow uses Production/US only. No SDK sandbox environment: use the configured sandbox site and optional override for testing. |
| Duplicate prevention | Primary-key claims in identity database precede writes; reject concurrent claims. In-memory mode is intentionally ephemeral. |
| Partial results | Product list includes a truncation indicator if the page cap is reached. |
| Unknown outcomes | Retain uncertain claims and re-read the same reference on requests and background sweep. Never retry a potentially executed write. |

### DUPLICATE CLAIMS
| Write | Where claim stored | What rejects second | Where caught | Where in code |
|---|---|---|---|---|
| CreateCustomer | Identity DB primary key per user | Duplicate primary key | BillingService.Claim | BillingService.Claim → BillingService.GetOrCreateCustomer |
| CreateSubscription | Identity DB primary key per user and product | Duplicate primary key | BillingService.Claim | BillingService.Claim → BillingService.Subscribe |

### PAGED READS
| Read | Cap | Caller indicator | Where in code |
|---|---|---|---|
| ListProductsForProductFamily | 20 pages of 100 | PlanList.Truncated | BillingService.GetPlans |

### UNKNOWN OUTCOMES
| Write | Re-read | Reference | Where in code | Test that fails connection |
|---|---|---|---|---|
| CreateCustomer | ReadCustomerByReference | stored claim reference | BillingService.GetOrCreateCustomer catch and BillingService.ReconcilePending | BillingRecoveryTests.LostResponsesAreReconciledWithoutResendingEitherWrite |
| CreateSubscription | FindSubscription | stored claim reference | BillingService.Subscribe catch and BillingService.ReconcilePending | BillingRecoveryTests.LostResponsesAreReconciledWithoutResendingEitherWrite |

## 6. Assumptions & Blockers
A 422 can describe a post-authentication flow, so claims remain pending until reconciliation or operator investigation rather than being automatically released. Enrollment uses invoice collection based on site architecture and disables invoice email. Development and Testing reject sites not marked as test by ReadSite. Jwt:SigningKey is configured separately and demo users are limited to Development and Testing. The app supplies only a username/email, so use that for customer first and last name when no profile name is available. Each user can subscribe once per plan through this flow; existing claims prevent accidental repeat purchases. In-memory mode loses claims and identity data on restart as explicitly accepted in the task. SDK project reference is machine-local and must be re-pointed in other environments.

## 7. Source labels
Contract sources above are plugin-relative SDK paths. Live provider behavior and eventual consistency remain UNVERIFIED; uncertain writes remain claimed until positively reconciled.

