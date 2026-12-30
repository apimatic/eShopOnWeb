# Maxio Advanced Billing plan

## Scope & sequence

1. Bind the PublicApi client and add durable duplicate prevention to the Identity database.
2. Offer plans via Products.ListProducts. Validate the selected handle against the same list before any write.
3. Resolve the JWT shopper using Identity. Use Customers.ReadCustomerByReference then Customers.CreateCustomer if absent.
4. Read Customers.ListCustomerSubscriptions for account and replay. Enroll via Subscriptions.CreateSubscription.
5. Test through PublicApi with simulated transport failures, then verify with the sandbox.

| Pattern | Exemplar |
| --- | --- |
| JWT minimal endpoint | src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs |
| Identity persistence | src/Infrastructure/Identity/AppIdentityDbContext.cs |
| Integration host | tests/PublicApiIntegrationTests/ProgramTest.cs |

## CONTRACT SHEET

Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Paths relative to plugin sdk/dotnet. Signature notation uses namespace aliases M = MaxioAdvancedBilling.Models, R = MaxioAdvancedBilling.Requests, E = MaxioAdvancedBilling.Errors, C = MaxioAdvancedBilling.Core. RequestOptions = C.RequestOptions. All return Task of the listed envelope. B = C.Exceptions.ApiException<C.ErrorResponse.RawError> (StatusCode, ReadAsBytes/String/Json). A = C.Exceptions.ApiException of the indicated type, also TryGetRawError(out C.ErrorResponse.RawError?) fallback. Only fields in use shown.

| Controller | Method | Record members | Body | Response | Error | Pages | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| Products | ListProducts(R.Products.ListProductsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Page int = 1, PerPage int = 20 (max 200), IncludeArchived bool? | none | IReadOnlyList<M.ProductResponse>, required Product (product) M.Product | B | manual page/per_page | map/operations/Products.md, Requests/Products/ListProductsRequest.cs |
| Customers | ReadCustomerByReference(R.Customers.ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Reference string required | none | M.CustomerResponse, required Customer (customer) M.Customer | B | none | map/operations/Customers.md |
| Customers | CreateCustomer(R.Customers.CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Body M.CreateCustomerRequest? | required Customer (customer) M.CreateCustomer with required FirstName (first_name), LastName (last_name), Email (email) strings, unique Reference (reference) string?. Omit location and tax fields | M.CustomerResponse as above | A E.CreateCustomerError.TryGetCustomerErrorResponseModel(out M.CustomerErrorResponseModel?) 422 | none | map/operations/Customers.md, Models/CreateCustomer.cs |
| Customers | ListCustomerSubscriptions(R.Customers.ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | CustomerId int required | none | IReadOnlyList<M.SubscriptionResponse> with Subscription (subscription) M.Subscription? | B | all | map/operations/Customers.md, Api/Customers.cs |
| Subscriptions | CreateSubscription(R.Subscriptions.CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Body M.CreateSubscriptionRequest? | required Subscription (subscription) M.CreateSubscription with ProductHandle (product_handle) string?, CustomerId (customer_id) int? both needed for chosen path, Reference (reference) string?, PaymentCollectionMethod (payment_collection_method) M.Enums.CollectionMethod?. Omit product ID, price point, customer attributes/reference and payment profile | M.SubscriptionResponse as above | A E.CreateSubscriptionError.TryGetErrorListResponseModel(out M.ErrorListResponseModel?) 422 | none | map/operations/Subscriptions.md, Models/CreateSubscription.cs |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Exact active plan handle in configured family | CreateSubscription ← ListProducts | SubscriptionService.SubscribeAsync before any creation |
| Customer belongs to current Identity user | ListCustomerSubscriptions and CreateSubscription ← ReadCustomerByReference or CreateCustomer | SubscriptionService checks customer reference and ID |

| Model | Fields and wire names | Source |
| --- | --- | --- |
| M.Product | Handle (handle), Name (name) string?, PriceInCents (price_in_cents) long?, Interval (interval) int?, IntervalUnit (interval_unit) M.Enums.IntervalUnit?, ArchivedAt (archived_at) DateTimeOffset?, RequireCreditCard (require_credit_card) bool?, ProductFamily (product_family) M.ProductFamily? with Handle (handle) string?, ArchivedAt (archived_at) DateTimeOffset? | Models/Product.cs, Models/ProductFamily.cs |
| M.Customer | Id (id) int?, Reference (reference) string? | Models/Customer.cs |
| M.Subscription | Id (id) int?, Reference (reference), Currency (currency) string?, Customer (customer) M.Customer?, Product (product) M.Product?, State (state) M.Enums.SubscriptionState?, NextAssessmentAt (next_assessment_at) DateTimeOffset?, ProductPriceInCents (product_price_in_cents) long? for subscribed version | Models/Subscription.cs |
| M.Enums.IntervalUnit | Day/day, Month/month | Models/Enums/IntervalUnit.cs |
| M.Enums.SubscriptionState | pending, failed_to_create, trialing, assessing, active, soft_failure, past_due, suspended, canceled, expired, paused, unpaid, trial_ended, on_hold, awaiting_signup. Pass through wire value | Models/Enums/SubscriptionState.cs |
| M.Enums.CollectionMethod | Automatic/automatic, Remittance/remittance, Prepaid/prepaid, Invoice/invoice. Use remittance for cardless relationship invoicing | Models/CreateSubscription.cs, Models/Enums/CollectionMethod.cs |
| Client | MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions) with C.Authentication.Basic.BasicAuthCredentials Username = API key and Password = x. Server.Production.Us.Site or BaseUrl | sdk-map.md |

## Trap notes

- Step 1 client lifetime and server selection can misroute traffic. MUST load dotnet-client-initialization
- Step 1 incomplete credentials can fail on first use. MUST load dotnet-authentication
- Step 1 timeout and retry scope can duplicate enrollments. MUST load dotnet-configuration-resilience
- Steps 2–4 request construction and cancellation affect every read and write. MUST load dotnet-calling-endpoints
- Steps 2–4 nullable envelopes and open enums can break projection. MUST load dotnet-models
- Steps 2–4 mismatched error bodies can bypass typed catches. MUST load dotnet-error-handling
- Step 5 mocks can miss transport behavior. MUST load dotnet-testing

## REQUIRED READING

- maxio-advanced-billing:dotnet-client-initialization — client
- maxio-advanced-billing:dotnet-authentication — credentials
- maxio-advanced-billing:dotnet-configuration-resilience — timeouts and retries
- maxio-advanced-billing:dotnet-calling-endpoints — calls
- maxio-advanced-billing:dotnet-models — projections
- maxio-advanced-billing:dotnet-error-handling — a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).
- maxio-advanced-billing:dotnet-testing — integration tests

## PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Validate Maxio:ApiKey, Maxio:ProductFamilyHandle and Maxio:Subdomain (unless Maxio:BaseUrl supplied) at startup. Basic password fixed by SDK contract |
| 2 | Secret sourcing & rotation | Development user-secrets, deployment configuration. Singleton captures options once on first resolution. Restart to rotate |
| 3 | Total timeout budget | 30 s linked endpoint deadline including reconciliation, 6 s per SDK attempt |
| 4 | Retry | One read retry, MaxRetries = 0 per write |
| 5 | Idempotency | Neither record has a key. Use unique local claims, deterministic references and provider re-reads |
| 6 | Observability | Warning with local trace, exception kind and provider status. Neither typed error declares a correlation ID. No raw bodies |
| 7 | Sensitive data | JSON only, disable SDK body logging with explicit null logger factory implementation, no form fields |
| 8 | Environment | Production group Us https://{site}.chargify.com (default), Eu https://{site}.ebilling.maxio.com. Unused Ebb Us and Eu https://events.chargify.com/{site}. No sandbox enum. Use supplied sandbox site and key for development, configured site per deployment, explicit BaseUrl wins |
| 9 | Concurrency | See duplicate claims |
| 10 | Partial results | See paged reads |
| 11 | Unknown outcomes | Preserve claim on uncertainty, reconcile inline and on subsequent reads. BillingReconciliationService.ExecuteAsync checks pending records every minute, retrying inconclusive lookups after 15 minutes |
| 12 | Missing local records | Always resolve by provider customer reference and list that customer's subscriptions |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| CreateCustomer | Identity database per site/user | primary key | BillingClaims catches DbUpdateException or in-memory ArgumentException and checks winner | BillingClaims.TryReserveAsync → SubscriptionService.SubscribeAsync / Customers.CreateCustomer |
| CreateSubscription | Identity database per site/user/handle | primary key | BillingClaims catches DbUpdateException or in-memory ArgumentException and checks winner | BillingClaims.TryReserveAsync → SubscriptionService.SubscribeAsync / Subscriptions.CreateSubscription |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| ListProducts | 50 pages of 200 | fail closed with 502 instead of returning partial results | SubscriptionService.ListPlansAsync throws InvalidBillingResponseException, BillingFilter.InvokeAsync maps to 502 |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| CreateCustomer | ReadCustomerByReference | Identity user reference | BillingClaims.GetOrCreateAsync catch → SubscriptionService.FindCustomerAsync, then SubscriptionService.ReconcileAsync if pending | SubscriptionTests.LostCustomerAndSubscriptionResponsesAreReconciledWithoutResending |
| CreateSubscription | ListCustomerSubscriptions | customer and deterministic subscription reference or matching plan | BillingClaims.GetOrCreateAsync catch → SubscriptionService.ListAsync, then SubscriptionService.ReconcileAsync if pending | SubscriptionTests.LostCustomerAndSubscriptionResponsesAreReconciledWithoutResending and UnconfirmedSubscriptionCannotBeSubmittedAgainWhileAwaitingVisibility |

## Assumptions & Blockers

- SubscribeEndpoint.HandleAsync requires an explicit productHandle. SubscriptionService.SubscribeAsync allows one enrollment per user and plan. Identity has no name fields, so the service uses a neutral shopper label and the account email.
- Verified in the sandbox. SubscriptionService.FindCustomerAsync treats only a customer lookup 404 as absence. Project rejects unusable success payloads and preserves nullable NextAssessmentAt.
- No planning blockers. SQL persistence is available. In-memory data and seeded Identity IDs are per run.
