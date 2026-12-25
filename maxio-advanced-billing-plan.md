# Maxio integration plan

## 1. Scope and sequence
1. Bind `Maxio:` and register SDK; use Identity database to claim each customer's enrollment before writes.
2. Read billing mode with `ReadSite`, list family products via `ListProductsForProductFamily`; allow only offered handles.
3. Look up/create customer (`ReadCustomerByReference`, `CreateCustomer`); enroll (`FindSubscription`, `CreateSubscription`); resolve uncertain writes by the same references.
4. Show the current subscription via `FindSubscription`; implement JWT endpoints, tests and sandbox verification.

## 2. CONTRACT SHEET
Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

| Controller and signature | Request and fields used | Response and errors | Pagination | Source |
| --- | --- | --- | --- | --- |
| Sites.ReadSite(RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | no request | MaxioAdvancedBilling.Models.SiteResponse.Site required; Site.Currency string?, RelationshipInvoicingEnabled bool?, Test bool?; Case B RawError | none | sdk/dotnet/map/operations/Sites.md, SiteResponse.cs, Site.cs |
| ProductFamilies.ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest: ProductFamilyId string required, Page int = 1, PerPage int = 20; handle uses `handle:` prefix | IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse> containing required Product; Product fields Id int?, Handle string?, Name string?, PriceInCents long?, Interval int?, IntervalUnit IntervalUnit?, ArchivedAt DateTimeOffset? | page, per_page max 200 | sdk/dotnet/map/operations/ProductFamilies.md and its request, ProductResponse.cs, Product.cs |
| Customers.ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest: Reference string required | MaxioAdvancedBilling.Models.CustomerResponse: required Customer, Customer.Id int?, Reference string?; Case B RawError | none | sdk/dotnet/map/operations/Customers.md, request and CustomerResponse.cs, Customer.cs |
| Customers.CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Body MaxioAdvancedBilling.Models.CreateCustomerRequest?; required Customer (customer) MaxioAdvancedBilling.Models.CreateCustomer; FirstName (first_name), LastName (last_name), Email (email) strings required; Reference (reference) string? | CustomerResponse; Case A CreateCustomerError.TryGetCustomerErrorResponseModel [422], TryGetRawError fallback | none | sdk/dotnet/map/operations/Customers.md, CreateCustomerOperationRequest.cs, CreateCustomerRequest.cs, CreateCustomer.cs |
| Subscriptions.FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest: Reference string? | MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription nullable: Id int?, State SubscriptionState?, ProductPriceInCents long?, Product Product?, Currency string?, NextAssessmentAt DateTimeOffset?, CurrentPeriodEndsAt DateTimeOffset?, Reference string?, Customer Customer?; Case A FindSubscriptionError.TryGetNoContent [404], TryGetRawError fallback | none | sdk/dotnet/map/operations/Subscriptions.md, FindSubscriptionRequest.cs, SubscriptionResponse.cs, Subscription.cs |
| Subscriptions.CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Body MaxioAdvancedBilling.Models.CreateSubscriptionRequest?; required Subscription (subscription) MaxioAdvancedBilling.Models.CreateSubscription; ProductHandle (product_handle) string?, CustomerId (customer_id) int?, Reference (reference) string?, PaymentCollectionMethod (payment_collection_method) CollectionMethod?; product handle and customer ID satisfy documented alternatives | SubscriptionResponse; Case A CreateSubscriptionError.TryGetErrorListResponseModel [422], TryGetRawError fallback | none | sdk/dotnet/map/operations/Subscriptions.md, CreateSubscriptionOperationRequest.cs, CreateSubscriptionRequest.cs, CreateSubscription.cs |

CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Handle supplied must be in configured family | CreateSubscription ← ListProductsForProductFamily | before CreateSubscription |
| Customer ID must be that of authenticated user | CreateSubscription ← ReadCustomerByReference or CreateCustomer | before CreateSubscription |

Enums: Product.IntervalUnit and Subscription.State are open values returned as strings. `MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance` is `remittance`, `.Invoice` is `invoice`; `SubscriptionService.Plans` reads the site's invoicing mode and `Subscribe` selects the corresponding value. Source: sdk/dotnet/src/MaxioAdvancedBilling/Models/Enums/CollectionMethod.cs. Client: `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBillingClientOptions)`, BasicAuth Username is API key, Password is `x`; `ServerEnvironment.Us`, Production site template or BaseUrl override. Source: sdk/dotnet/sdk-map.md.

## 3. Trap notes
- Client lifetime and DNS refresh — MUST load maxio-advanced-billing:dotnet-client-initialization.
- Missing credentials can fail late — MUST load maxio-advanced-billing:dotnet-authentication.
- Request record and envelope mismatch breaks calls — MUST load maxio-advanced-billing:dotnet-calling-endpoints.
- Open enums and nullable envelopes need handling — MUST load maxio-advanced-billing:dotnet-models.
- Provider errors and malformed responses need a common boundary — MUST load maxio-advanced-billing:dotnet-error-handling.
- Retries, timeouts, logging and page limits affect billing safety — MUST load maxio-advanced-billing:dotnet-configuration-resilience.
- Test failed connections at the HTTP seam — MUST load maxio-advanced-billing:dotnet-testing.

## 4. REQUIRED READING
- maxio-advanced-billing:dotnet-client-initialization · client
- maxio-advanced-billing:dotnet-authentication · configuration
- maxio-advanced-billing:dotnet-calling-endpoints · calls
- maxio-advanced-billing:dotnet-models · models
- maxio-advanced-billing:dotnet-error-handling · error boundary
- maxio-advanced-billing:dotnet-configuration-resilience · resilience
- maxio-advanced-billing:dotnet-testing · tests

A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS
| Concern | Decision |
| --- | --- |
| Credential fail-fast | IConfiguration Maxio:ApiKey and Maxio:Subdomain required at startup; ProductFamilyHandle also required. |
| Secret sourcing and rotation | User secrets locally, deployment secret configuration elsewhere; singleton captures settings, restart for rotation. |
| Total timeout budget | SDK timeout 10 seconds, retries disabled; each provider call bounded 10 seconds. |
| Write retry | SDK retries disabled, including writes. |
| Idempotency and ambiguous writes | Both create request records lack caller keys; persist claim before sending and reconcile by reference. Never release unknown claims on missing lookup. |
| Observability | Log SDK request/status and sanitized exception type; application does not currently extract provider correlation headers; never log bodies, email, or API key. |
| Sensitive data | Customer JSON carries personal data; request-body logging off, LoggerFactory set explicitly; no form bodies used. |
| Environment selection | SDK Us and Eu groups Production and Ebb. Scope uses only Production Us (`https://{site}.chargify.com`); override applies verbatim; Ebb unused. No SDK sandbox enum: development checks `Site.Test` before billing. |
| Duplicate prevention | SQL-backed Identity claim key is user ID; in-memory test provider enforces primary key only for process lifetime. |
| Partial results | Plan listing returns explicit truncated flag; enrollment refuses incomplete catalog. |
| Unknown outcomes | Reference lookup in write catch; worker revisits durable unknown claims and only continues when the customer can be identified and a subscription-write claim is acquired. Unresolved absence remains blocked for operator investigation. |

DUPLICATE CLAIMS
| Write | Where claim stored | What rejects second | Where caught | Where in code |
| --- | --- | --- | --- | --- |
| CreateCustomer | Identity DB primary key per user | primary key collision | SubscriptionService.Subscribe catches DbUpdateException/ArgumentException | SubscriptionService.Subscribe claim save → Customers.CreateCustomer |
| CreateSubscription | Identity DB primary key plus concurrency token on status | primary key collision, then status concurrency conflict on recovery | SubscriptionService.Subscribe and ClaimSubscriptionWrite | SubscriptionService.ClaimSubscriptionWrite → SubscriptionService.CreateSubscription |

PAGED READS
| Read | Cap | Caller indication | Where in code |
| --- | --- | --- | --- |
| ListProductsForProductFamily | 100 pages of 200 | truncated response field; refuse writes on truncated catalog | SubscriptionService.Plans |

UNKNOWN OUTCOMES
| Write | Re-read | Reference | Where in code | Test that fails connection |
| --- | --- | --- | --- | --- |
| CreateCustomer | ReadCustomerByReference | stable local user reference | SubscriptionService.Subscribe catch and ReconcilePending | SubscriptionServiceTests.LostCreateResponseIsReconciledWithoutAnotherWrite; BackgroundRecoveryContinuesAfterCustomerBecomesVisible |
| CreateSubscription | FindSubscription | stable enrollment reference | SubscriptionService.CreateSubscription catch and ReconcilePending | SubscriptionServiceTests.LostCreateResponseIsReconciledWithoutAnotherWrite; UnresolvedWriteRemainsClaimedAndIsNotRetried |

## 6. Assumptions & Blockers
- One enrollment per user is the selected duplicate-prevention policy. An unresolved outcome remains blocked until reconciliation succeeds.
- In-memory mode loses identities and claims on restart; production requires migrated durable SQL database.
- PublicApi requires a configured `Jwt:SigningKey` outside development; the reference app's seeded demo accounts still use a known password and must be removed or replaced before production.
- Billing is by invoice/remittance, not automatic card collection; confirm the site's invoicing settings before deployment.

## 7. Source labels
Operations and models above cite plugin-relative SDK source; application architecture and safety policies are design decisions; live provider behavior is unverified until sandbox testing.
