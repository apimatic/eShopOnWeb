# Maxio Advanced Billing integration

## 1. Scope & sequence

1. Wire the plugin SDK in PublicApi. Follow JWT route registration in src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs, token issuance in src/Infrastructure/Identity/IdentityTokenClaimService.cs and EF storage in src/Infrastructure/Identity/AppIdentityDbContext.cs.
2. Discover recurring plans with ListProductsForProductFamily. Validate selection before any writes.
3. Resolve ownership via ReadCustomerByReference and CreateCustomer. Read ListCustomerSubscriptions before CreateSubscription, on recovery and for account display.
4. Exercise the JWT routes and simulate failures following tests/PublicApiIntegrationTests/ProgramTest.cs. Run a sandbox smoke test.

## 2. CONTRACT SHEET

Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Paths relative to plugin sdk/dotnet. Namespace key for compact signatures under MaxioAdvancedBilling is R = Requests.<controller>, M = Models, E = Errors, RequestOptions = Core.RequestOptions. B = Core.Exceptions.ApiException<Core.ErrorResponse.RawError>. A = Core.Exceptions.ApiException<E.OperationError> with TryGetRawError(out Core.ErrorResponse.RawError?) fallback. ! required, ? optional. Return values below are inside Task.

Controller | Signature | R request members | M body | Response | Errors | Pagination | Source
---|---|---|---|---|---|---|---
ProductFamilies | ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | ProductFamilyId string! (handle: prefix), Page int=1, PerPage int=20, IncludeArchived bool? | none | IReadOnlyList<M.ProductResponse> → Product(product) M.Product! | A ListProductsForProductFamilyError 404 TryGetString(out string?) | manual, max 200 | map/operations/ProductFamilies.md, Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs
Customers | ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Reference string! | none | M.CustomerResponse → Customer(customer) M.Customer! | B | none | map/operations/Customers.md, Api/Customers.cs
Customers | CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Body M.CreateCustomerRequest? | Customer(customer) M.CreateCustomer! → FirstName(first_name), LastName(last_name), Email(email) string!, Reference(reference) string? unique. No address or locale | M.CustomerResponse as above | A CreateCustomerError 422 TryGetCustomerErrorResponseModel(out M.CustomerErrorResponseModel?) Errors(errors) M.AnyOf.ErrorsCustomerErrorResponse? | none | map/operations/Customers.md, Models/CreateCustomer.cs
Customers | ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | CustomerId int! | none | IReadOnlyList<M.SubscriptionResponse> → Subscription(subscription) M.Subscription? | B | none | map/operations/Customers.md, Api/Customers.cs
Subscriptions | CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Body M.CreateSubscriptionRequest? | Subscription(subscription) M.CreateSubscription! → ProductHandle(product_handle) string?, CustomerId(customer_id) int?, Reference(reference) string?. PaymentCollectionMethod(payment_collection_method) M.Enums.CollectionMethod? = Remittance for card-free billing. First two fulfill required alternatives. Omit product ID, customer reference/attributes, payment profile, price overrides | M.SubscriptionResponse as above | A CreateSubscriptionError 422 TryGetErrorListResponseModel(out M.ErrorListResponseModel?) Errors(errors) IReadOnlyList<string>! | none | map/operations/Subscriptions.md, Api/Subscriptions.cs, Models/CreateSubscription.cs

### CROSS-OPERATION INVARIANTS

Invariant | Operations | Enforced where
---|---|---
Exact plan handle in configured family's unarchived recurring offers | CreateSubscription ← ListProductsForProductFamily | SubscriptionService.SubscribeAsync before customer or subscription creation
Provider customer ID must belong to authenticated reference | CreateSubscription ← ReadCustomerByReference or CreateCustomer | MaxioBilling.CustomerId before enrollment

Type | Fields or values | Source
---|---|---
M.Product | Handle(handle), Name(name) string?, PriceInCents(price_in_cents) long?, Interval(interval) int?, IntervalUnit(interval_unit) M.Enums.IntervalUnit?, ArchivedAt(archived_at) DateTimeOffset?, ProductFamily(product_family) M.ProductFamily? with Handle(handle) string?, ArchivedAt(archived_at) DateTimeOffset? | Models/Product.cs, Models/ProductFamily.cs
M.Customer | Id(id) int?, Reference(reference) string? | Models/Customer.cs
M.Subscription | Id(id) int?, Reference(reference), Currency(currency) string?, State(state) M.Enums.SubscriptionState?, ProductPriceInCents(product_price_in_cents) long?, NextAssessmentAt(next_assessment_at), CurrentPeriodEndsAt(current_period_ends_at) DateTimeOffset?, Customer(customer) M.Customer?, Product(product) M.Product? | Models/Subscription.cs
M.Enums.CollectionMethod | automatic, remittance, prepaid, invoice | Models/Enums/CollectionMethod.cs
M.Enums.IntervalUnit | day, month | Models/Enums/IntervalUnit.cs
M.Enums.SubscriptionState | pending, failed_to_create, trialing, assessing, active, soft_failure, past_due, suspended, canceled, expired, paused, unpaid, trial_ended, on_hold, awaiting_signup. Preserve wire value | Models/Enums/SubscriptionState.cs
MaxioAdvancedBilling.MaxioAdvancedBillingClient | (HttpClient httpClient, MaxioAdvancedBillingClientOptions options), BasicAuth = Core.Authentication.Basic.BasicAuthCredentials, Username from Maxio:ApiKey, Password literal x, Server.Production.Us.Site or BaseUrl | sdk-map.md

## 3. Trap notes

- 1. Incorrect client lifetime loses connection pooling. MUST load dotnet-client-initialization
- 1. Missing credential parts break calls. MUST load dotnet-authentication
- 1–3. Retry boundaries can duplicate charges or exceed deadlines. MUST load dotnet-configuration-resilience
- 2. Request records and envelopes can be confused. MUST load dotnet-calling-endpoints
- 2–3. Unknown state values can break projections. MUST load dotnet-models
- 3. Unexpected response shapes can escape error handling. MUST load dotnet-error-handling
- 4. Incorrect mocks may bypass serialization. MUST load dotnet-testing

## 4. REQUIRED READING

- maxio-advanced-billing:dotnet-getting-started · SDK map
- maxio-advanced-billing:dotnet-client-initialization · 1
- maxio-advanced-billing:dotnet-authentication · 1
- maxio-advanced-billing:dotnet-configuration-resilience · 1–3
- maxio-advanced-billing:dotnet-calling-endpoints · 2–3
- maxio-advanced-billing:dotnet-models · 2–3
- maxio-advanced-billing:dotnet-error-handling · 3
- maxio-advanced-billing:dotnet-testing · 4

a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

Concern | Decision
---|---
Credential fail-fast | Bind Maxio section and validate ApiKey, ProductFamilyHandle and Subdomain unless BaseUrl supplies the address. Reject blanks at startup.
Secret sourcing & rotation | Development user-secrets, deployment configuration. Singleton SDK options captured on first resolve. Restart on rotation.
Total timeout budget | Allow 22 s for normal work including retries, 6 s per attempt. A failed write gets up to 8 s for reconciliation independently of client disconnect, for a total budget of 30 s.
Retry decision | One read retry, MaxRetries=0 on each write.
Idempotency | Neither operation request has a key. Use customer reference and customer-scoped subscriptions by handle with deterministic subscription reference.
Observability | Warning on failed upstream operation with status/category and local trace, no correlation field declared in error models. Info on recovered writes.
Sensitive data | JSON only, no form keys. Explicit null logger factory, body logging disabled. No personal data, responses or provider messages logged.
Environment | Production group Us https://{site}.chargify.com (default site placeholder subdomain), Eu https://{site}.ebilling.maxio.com. Ebb both https://events.chargify.com/{site} unused. No sandbox enum. Use supplied sandbox site on Us, explicit Maxio:BaseUrl wins across deployments.
Duplicate prevention | See DUPLICATE CLAIMS.
Partial results | See PAGED READS.
Unknown outcomes | See UNKNOWN OUTCOMES. Block additional writes if inconclusive.
Missing local records | Always look up customer by authenticated reference and read provider subscriptions even with no local records.

### DUPLICATE CLAIMS

Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code
---|---|---|---|---
CreateCustomer | Identity EF claim per site/user | primary key | claim insert catches DbUpdateException or in-memory ArgumentException and verifies key | BillingWrites.TryClaimAsync → MaxioBilling.CreateCustomerAsync
CreateSubscription | Identity EF claim per site/user/handle | primary key | same insert catch | BillingWrites.TryClaimAsync → MaxioBilling.CreateSubscriptionAsync

### PAGED READS

Read | What caps it | How the caller learns the answer was cut short | Where in the code
---|---|---|---
ListProductsForProductFamily | 50 pages of 200 | Fail entire request with 502 problem, never offer partial results | MaxioBilling.ListPlansAsync → BillingRoute.HandleAsync

### UNKNOWN OUTCOMES

Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection
---|---|---|---|---
CreateCustomer | ReadCustomerByReference | Identity ID based customer reference | BillingWrites.EnsureAsync catch → MaxioBilling.FindCustomerAsync | SubscriptionTests.ReconcilesLostCustomerAndSubscriptionResponses
CreateSubscription | ListCustomerSubscriptions | resolved customer and selected product handle | BillingWrites.EnsureAsync catch → MaxioBilling.ListSubscriptionsAsync | SubscriptionTests.ReconcilesLostCustomerAndSubscriptionResponses and UnknownOutcomeBlocksResendUntilVisible

## 6. Assumptions & Blockers

- SubscriptionService.SubscribeAsync returns the existing enrollment per user and plan even after state changes. Cancellation and reactivation remain separate concerns.
- Identity has email but no profile names. MaxioBilling.CreateCustomerAsync supplies neutral customer names.
- The sandbox returned 404 for absent customer references and required remittance to enroll without a card. MaxioBilling checks response envelopes, ownership and plan details. No blockers.
