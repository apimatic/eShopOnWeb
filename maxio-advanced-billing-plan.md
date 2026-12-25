# Maxio Advanced Billing integration plan

## 1. Scope & sequence
1. Bind and validate the four Maxio configuration keys; configure the SDK client and server address.
2. Read the configured family by handle, then list plans using bounded page-number pagination; inspect site architecture for cardless enrollment.
3. Add durable customer and enrollment claim records to the Identity database. Save each claim before its provider write.
4. Resolve/create customers by stable reference; reconcile uncertain outcomes with ReadCustomerByReference.
5. Validate submitted plan handles against the offered catalog; create/reconcile subscriptions with stable references.
6. Add JWT-authenticated GET /api/subscription-plans, POST /api/subscriptions, GET /api/my-subscriptions.
7. Add transport-stub tests for mappings, duplicate claims, ambiguous outcomes; build and exercise sandbox flow.

## 2. CONTRACT SHEET

Signatures below are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.

Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

| Controller property and signature | Request record and members | Body model and fields | Response envelope and fields read | Error case and accessors | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- |
| client.ProductFamilies.ListProductsForProductFamily(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default) | MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest: ProductFamilyId string required (use handle: plus configured family handle); Page int optional default 1; PerPage int optional default 20, max 200; omit other filters | none | IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>; each MaxioAdvancedBilling.Models.ProductResponse.Product (product, required) supplies Id, Handle, Name, PriceInCents, Interval, IntervalUnit, ArchivedAt, RequireCreditCard, ProductPricePointHandle, MaxioAdvancedBilling.Models.ProductFamily.Handle | Case A MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>; TryGetString [404]; inherited TryGetRawError fallback | Manual page loop; 200/page; cap 5 pages plus lookahead | map/operations/ProductFamilies.md; Type sources there |
| client.Customers.ReadCustomerByReference(MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default) | MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest: Reference string required | none | MaxioAdvancedBilling.Models.CustomerResponse.Customer (customer) supplies Id, Reference, Email | Case B MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>; status 404 means not found | none | map/operations/Customers.md; Models/CustomerResponse.cs, Models/Customer.cs, Requests/Customers/ReadCustomerByReferenceRequest.cs |
| client.Customers.CreateCustomer(MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default) | MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest: Body MaxioAdvancedBilling.Models.CreateCustomerRequest? optional | MaxioAdvancedBilling.Models.CreateCustomerRequest.Customer (customer, required) is MaxioAdvancedBilling.Models.CreateCustomer: FirstName string required, LastName string required, Email string required, Reference string? optional | MaxioAdvancedBilling.Models.CustomerResponse.Customer supplies Id, Reference | Case A MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>; TryGetCustomerErrorResponseModel [422]; inherited TryGetRawError fallback | none | map/operations/Customers.md; Api/Customers.cs and named Type sources |
| client.Subscriptions.FindSubscription(MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default) | MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest: Reference string? optional | none | MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription supplies Id, Reference, State, Product, ProductPriceInCents, CurrentPeriodEndsAt, NextAssessmentAt, Currency | Case A MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>; TryGetNoContent [404]; inherited TryGetRawError fallback | none | map/operations/Subscriptions.md; Api/Subscriptions.cs and named Type sources |
| client.Subscriptions.CreateSubscription(MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default) | MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest: Body MaxioAdvancedBilling.Models.CreateSubscriptionRequest? optional | MaxioAdvancedBilling.Models.CreateSubscriptionRequest.Subscription (subscription, required) is MaxioAdvancedBilling.Models.CreateSubscription: ProductHandle string? required unless ProductId; CustomerId int? required unless CustomerReference/customer attributes; Reference string? optional; PaymentCollectionMethod selected from ReadSite architecture; omit payment details | MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription supplies FindSubscription confirmation fields | Case A MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>; TryGetErrorListResponseModel [422]; inherited TryGetRawError fallback | none | map/operations/Subscriptions.md; Api/Subscriptions.cs and named Type sources |
| client.Customers.ListCustomerSubscriptions(MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default) | MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest: CustomerId int required | none | IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>; each Subscription as above | Case B MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError> | none | map/operations/Customers.md and named Type sources |
| client.Sites.ReadSite(MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default) | none | none | MaxioAdvancedBilling.Models.SiteResponse.Site supplies RelationshipInvoicingEnabled | Case B MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError> | none | map/operations/Sites.md; Models/SiteResponse.cs, Models/Site.cs |

### CROSS-OPERATION INVARIANTS
| Invariant | Operations | Enforced where |
| --- | --- | --- |
| POST planHandle must be one of the plans offered by the configured family | CreateSubscription <- ListProductsForProductFamily used for plan catalog | Match against current catalog before any provider write |
| Cardless first subscription charge | CreateSubscription <- Sites.ReadSite | Use `invoice` for Statements Architecture or `remittance` for Relationship Invoicing |

Enums: `CollectionMethod.Invoice` and `CollectionMethod.Remittance` are selected from the site architecture. `IntervalUnit` and `SubscriptionState` are returned using their raw Value strings. Shapes are from the generated files named above.

Client/auth/server facts: MaxioAdvancedBilling.MaxioAdvancedBillingClient(System.Net.Http.HttpClient, MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions); HTTP Basic MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions.BasicAuth uses API key username and SDK-documented literal x password. Scoped calls use Production group only. US template https://{site}.chargify.com; EU https://{site}.ebilling.maxio.com; site comes from subdomain. SDK map has no sandbox server enum; sandbox isolation uses sandbox key/site. Maxio:BaseUrl overrides selected Production base URL verbatim. SDK POST Idempotency-Key headers are fresh GUIDs, not provider idempotency keys. Writes use MaxRetries=0 and an AsyncLocal-backed DelegatingHandler that rejects a second send within one write scope.

### Trap notes
- Client and HttpClient lifetime affect reconnect/DNS — MUST load maxio-advanced-billing:dotnet-client-initialization.
- Basic auth has two required members — MUST load maxio-advanced-billing:dotnet-authentication.
- Calls use request records and response envelopes — MUST load maxio-advanced-billing:dotnet-calling-endpoints.
- Nullable response fields and open enums need deliberate handling — MUST load maxio-advanced-billing:dotnet-models.
- Typed/raw errors, connection failures and malformed bodies differ — MUST load maxio-advanced-billing:dotnet-error-handling.
- Product reads paginate and POST retry/idempotency can repeat writes — MUST load maxio-advanced-billing:dotnet-configuration-resilience.
- Ambiguity tests must fail transport after the fake provider records a write — MUST load maxio-advanced-billing:dotnet-testing.

### REQUIRED READING
- maxio-advanced-billing:dotnet-client-initialization — client, DI, HTTP lifetime.
- maxio-advanced-billing:dotnet-authentication — Basic auth and startup failure.
- maxio-advanced-billing:dotnet-calling-endpoints — request records, calls, envelopes.
- maxio-advanced-billing:dotnet-models — generated models and enums.
- maxio-advanced-billing:dotnet-error-handling — error and exception paths.
- maxio-advanced-billing:dotnet-configuration-resilience — timeout, retry, paging, URL, logging, unknown writes.
- maxio-advanced-billing:dotnet-testing — stub transport tests.

A body that does not match its declared type — a drifted or malformed 2xx response (a missing required member) or a non-2xx body that does not match its operation's generated {Operation}Error shape — surfaces as ResponseDeserializationException, an ApiException that keeps the HTTP status and names the target type but is not an ApiException<TError>; a catch ladder that handles only ApiException<TError> lets it escape, so it must also catch ResponseDeserializationException (or ApiException).

### PRODUCTION READINESS
| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Bind Maxio:ApiKey, Maxio:Subdomain, Maxio:ProductFamilyHandle, optional Maxio:BaseUrl. Require nonblank API key, subdomain and family at startup. Set both BasicAuth members (API key and documented x password). |
| 2 | Secret sourcing and rotation | Development uses .NET user-secrets populated from MAXIO_API_KEY, MAXIO_SITE_SUBDOMAIN, MAXIO_DEFAULT_PRODUCT_FAMILY; deployments may use environment configuration. Build singleton client/options once; rotation requires restart. |
| 3 | Total timeout | SDK attempt timeout 3s; GET retries at most once; write retries zero; linked endpoint cancellation budget 45s includes pages/reconciliation. |
| 4 | Write retries | CreateCustomer and CreateSubscription use per-call MaxRetries=0 and a write-once DelegatingHandler; GETs may retry once. |
| 5 | Idempotency and ambiguity | Neither provider write has a real request-record key. Customer reference is stable per user and the CreateCustomer remarks require it to be unique; subscription reference derives from user + required HTTP Idempotency-Key. Save app claims before writes; reconcile by ReadCustomerByReference / FindSubscription; retain unresolved claims and refuse another provider write. |
| 6 | Observability | Log operation, sanitized request URI, HTTP status, Activity trace id; never log provider body. Mapped contracts expose no provider body correlation id, so none is logged. |
| 7 | Sensitive data | CreateCustomer includes name/email. Set LogRequestBody=false and explicitly assign host ILoggerFactory; do not log request DTOs or provider response bodies. |
| 8 | Environment | Production group only. MAXIO_ENVIRONMENT selects SDK US/EU region; sandbox selected by sandbox key and subdomain. Honor Maxio:BaseUrl verbatim. SDK has no sandbox enum. |
| 9 | Duplicate prevention | Primary-key claims below in Identity database; SQL deployments keep them across processes. In-memory local run enforces within-process claims only. |
| 10 | Partial results | Plan read caps at 5 pages x 200 plus lookahead. SubscriptionPlansResponse.IsTruncated reports a cut result. |
| 11 | Unknown outcomes | On transport/timeout/deserialization or non-validation provider failure during create, immediately query reference. If found, record and return; if absent, retain Unknown and do not repeat POST. |

#### DUPLICATE CLAIMS
| Write | Claim store | What rejects second | Where caught | Where in code |
| --- | --- | --- | --- | --- |
| CreateCustomer | MaxioCustomerLink.UserId primary key in AppIdentityDbContext | Store rejects duplicate key | Catch store unique-key exception and load existing claim | MaxioSubscriptionService.ClaimCustomerAsync |
| CreateSubscription | MaxioSubscriptionEnrollment.EnrollmentKey primary key in AppIdentityDbContext | Store rejects duplicate key | Catch store unique-key exception and load existing enrollment | MaxioSubscriptionService.ClaimEnrollmentAsync |

#### PAGED READS
| Read | Cap | Caller-visible truncation | Where in code |
| --- | --- | --- | --- |
| ListProductsForProductFamily | Five pages of 200 plus one lookahead | SubscriptionPlansResponse.IsTruncated set from lookahead | MaxioSubscriptionService.GetPlansCoreAsync |

#### UNKNOWN OUTCOMES
| Write | Re-read operation | Reference | Where in code | Test that fails connection |
| --- | --- | --- | --- | --- |
| CreateCustomer | ReadCustomerByReference | SHA-256 reference derived from Identity user ID, with lookup fallback for username-based records | MaxioSubscriptionService.EnsureCustomerAsync / ReconcileCustomerWriteAsync | MaxioSubscriptionServiceTests.Subscribe_reconciles_unknown_writes_and_replay_returns_same_subscription |
| CreateSubscription | FindSubscription | Stable reference derived from authenticated username + HTTP Idempotency-Key | MaxioSubscriptionService.ReconcileSubscriptionWriteAsync | MaxioSubscriptionServiceTests.Subscribe_reconciles_unknown_writes_and_replay_returns_same_subscription |

## Assumptions & Blockers
- POST /api/subscriptions requires Idempotency-Key; client reuses it for retries of one enrollment.
- ApplicationUser has no name fields; use authenticated username as Maxio first name and a fixed app label as last name.
- Development/testing uses supplied sandbox API key/site; SDK itself has no sandbox enum.
- The installed plugin exposes SDK source rather than a package in the configured feeds; PublicApi.csproj supports `MaxioAdvancedBillingSdkProject` to override the installed source path.
