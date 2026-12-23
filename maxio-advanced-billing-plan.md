# Maxio integration plan

## Scope & sequence
1. Configure SDK authentication and US Production server; list family products by handle with pages.
2. Claim customer creation in CatalogContext, look up by reference, create only for a new claim; reconcile using the reference.
3. Claim subscription per user and plan before creation; validate its handle against the family listing, create using the claimed customer and reference; reconcile by reference.
4. Query customer subscriptions from Maxio for the authenticated user, and expose authenticated PublicApi endpoints.

## CONTRACT SHEET
Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

| Controller · method | Request and body | Response · error · pagination | Source |
| --- | --- | --- | --- |
| `ProductFamilies.ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: ProductFamilyId string required (handle: prefix), Page int, PerPage int (max 200) | list of `MaxioAdvancedBilling.Models.ProductResponse` with required Product: `Product` (id, name, handle, price_in_cents, interval, interval_unit, archived_at all nullable); `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`: TryGetString 404 / TryGetRawError; page until short page | sdk/dotnet/map/operations/ProductFamilies.md; sdk/dotnet/src/MaxioAdvancedBilling/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs; sdk/dotnet/src/MaxioAdvancedBilling/Models/Product.cs |
| `Customers.ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`: Reference string required | `MaxioAdvancedBilling.Models.CustomerResponse.Customer` required, `Customer.Id` nullable int; `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>` | sdk/dotnet/map/operations/Customers.md; sdk/dotnet/src/MaxioAdvancedBilling/Models/Customer.cs |
| `Customers.CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest.Body` optional `MaxioAdvancedBilling.Models.CreateCustomerRequest`, required Customer (`customer`) with `MaxioAdvancedBilling.Models.CreateCustomer` required FirstName (`first_name`), LastName (`last_name`), Email (`email`), optional Reference (`reference`) | CustomerResponse; `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`: TryGetCustomerErrorResponseModel 422 / TryGetRawError | sdk/dotnet/map/operations/Customers.md; sdk/dotnet/src/MaxioAdvancedBilling/Models/CreateCustomer.cs |
| `Customers.ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest.CustomerId` required int | list of `MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription` nullable, fields id, state, product, product_price_in_cents, next_assessment_at, current_period_ends_at, currency, reference; `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; no paging interface | sdk/dotnet/map/operations/Customers.md; sdk/dotnet/src/MaxioAdvancedBilling/Models/Subscription.cs |
| `Subscriptions.CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest.Body` optional `MaxioAdvancedBilling.Models.CreateSubscriptionRequest` with required Subscription (`subscription`): `MaxioAdvancedBilling.Models.CreateSubscription` optional ProductHandle (`product_handle`), CustomerId (`customer_id`), Reference (`reference`), PaymentCollectionMethod (`payment_collection_method`, remittance); product handle and customer ID supplied to satisfy documented alternatives | SubscriptionResponse; `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`: TryGetErrorListResponseModel 422 / TryGetRawError | sdk/dotnet/map/operations/Subscriptions.md; sdk/dotnet/src/MaxioAdvancedBilling/Models/CreateSubscription.cs |
| `Subscriptions.FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest.Reference` optional string | SubscriptionResponse; `ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`: TryGetNoContent 404 / TryGetRawError | sdk/dotnet/map/operations/Subscriptions.md; sdk/dotnet/src/MaxioAdvancedBilling/Requests/Subscriptions/FindSubscriptionRequest.cs |

### CROSS-OPERATION INVARIANTS
| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Selected product must be offered by configured family | CreateSubscription ← ListProductsForProductFamily | subscription service before claim and create |
| Customer ID must come from lookup/create for this authenticated user | CreateSubscription ← ReadCustomerByReference/CreateCustomer | subscription service before create |

Enums: `MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance` = remittance; `MaxioAdvancedBilling.Models.Enums.IntervalUnit`: day, month; `SubscriptionState` is open, preserve its Value. Basic auth uses API key username and password `x`. `ServerEnvironment.Us`, `Server.Production.Us.Site`, optional `Server.Production.Us.BaseUrl`.

## Trap notes
- Initialize long-lived client and avoid DNS staleness: MUST load maxio-advanced-billing:dotnet-client-initialization.
- Bind both authentication halves: MUST load maxio-advanced-billing:dotnet-authentication.
- Calls accept request records and response envelopes: MUST load maxio-advanced-billing:dotnet-calling-endpoints.
- Enum and nullable shapes can drift: MUST load maxio-advanced-billing:dotnet-models.
- Classify SDK failures without disclosing provider bodies: MUST load maxio-advanced-billing:dotnet-error-handling.
- Bound calls, writes and pagination; disable sensitive body logging: MUST load maxio-advanced-billing:dotnet-configuration-resilience.
- Exercise connection loss and outgoing requests with HTTP seam: MUST load maxio-advanced-billing:dotnet-testing.

## REQUIRED READING
- maxio-advanced-billing:dotnet-client-initialization · registration
- maxio-advanced-billing:dotnet-authentication · credentials
- maxio-advanced-billing:dotnet-calling-endpoints · calls
- maxio-advanced-billing:dotnet-models · models
- maxio-advanced-billing:dotnet-error-handling · boundary
- maxio-advanced-billing:dotnet-configuration-resilience · timeout, pagination, logging
- maxio-advanced-billing:dotnet-testing · tests

A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## PRODUCTION READINESS
| Concern | Decision |
| --- | --- |
| Credentials | IConfiguration Maxio:ApiKey/Subdomain/ProductFamilyHandle checked at startup; BaseUrl optional |
| Rotation | user-secrets locally, deployment configuration elsewhere; singleton captures settings until restart |
| Timeout | retries disabled, per SDK attempt 15 seconds; request cancellation also applies |
| Retry ownership | SDK does not retry writes or reads |
| Idempotency | neither write exposes a request-record key; deterministic application references and durable claims; no resend after ambiguous failure |
| Observability | log status and operation without request bodies or customer data |
| Sensitive data | customer has email/name; body logging off, explicit LoggerFactory; no form requests |
| Environment | Production US `{site}.chargify.com`, EU `{site}.ebilling.maxio.com`; Ebb US/EU `events.chargify.com/{site}` unused; sandbox site selected by config, no distinct SDK sandbox environment; optional exact override |
| Concurrency | Primary-key claim in existing CatalogContext before each write; database rejects duplicates |
| Partial results | Product list page cap fails closed with 503, never presents partial catalog |
| Unknown outcomes | reference lookups on failed writes and later requests; uncertain claims remain locked, never resubmit automatically |

### DUPLICATE CLAIMS
| Write | Where the claim is stored | What rejects the second one | Where rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| customer | CatalogContext claim table | primary key | SubscriptionService.Claim | SubscriptionService.Claim → SubscriptionService.EnsureCustomer |
| subscription | CatalogContext claim table | primary key | SubscriptionService.Claim | SubscriptionService.Claim → SubscriptionService.Subscribe |

### PAGED READS
| Read | What caps it | How caller learns | Where in code |
| --- | --- | --- | --- |
| ListProductsForProductFamily | 100 pages of 200 | 503 instead of incomplete result | SubscriptionService.Plans |

### UNKNOWN OUTCOMES
| Write | Re-read | Reference | Where in code | Test that fails connection |
| --- | --- | --- | --- | --- |
| customer | ReadCustomerByReference | persisted user reference | SubscriptionService.EnsureCustomer catch | SubscriptionRecoveryTests.LostCreateResponsesAreReconciledAndNeverResent |
| subscription | FindSubscription | persisted user/plan reference | SubscriptionService.Subscribe catch | SubscriptionRecoveryTests.LostCreateResponsesAreReconciledAndNeverResent |

## Assumptions & Blockers
- One subscription per user and plan through this flow; a repeated request returns the existing subscription. In-memory development data is intentionally non-durable.
- SDK source is provided only by this installed plugin; builds on other machines need that project reference repointed.

