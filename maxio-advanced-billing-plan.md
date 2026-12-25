# Maxio Advanced Billing integration plan

## 1. Scope and sequence
1. Configure the generated client and settings; implement database-backed claims and migration.
2. ReadSite and ListProductsForProductFamily for offered plans; ReadCustomerByReference/CreateCustomer; FindSubscription/CreateSubscription; ListSubscriptions for current account.
3. Exercise authenticated API and ambiguous write recovery against tests and sandbox.

## 2. CONTRACT SHEET
Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

| Controller · signature | Request/body and response fields used | Error / paging | Source |
| --- | --- | --- | --- |
| Sites · ReadSite(RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | No request record; SiteResponse.Site (site) required, Site.Currency (currency) string?, Site.RelationshipInvoicingEnabled (relationship_invoicing_enabled) bool? | B RawError; no pagination | sdk/dotnet/map/operations/Sites.md; sdk/dotnet/src/MaxioAdvancedBilling/Models/Site.cs |
| ProductFamilies · ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | ProductFamilyId string required (handle: prefix); Page, PerPage int; ProductResponse.Product (product), Product Handle (handle), Name (name), PriceInCents (price_in_cents), Interval (interval), IntervalUnit (interval_unit), ArchivedAt (archived_at), RequireCreditCard (require_credit_card) optional | A ListProductsForProductFamilyError TryGetString 404 / TryGetRawError; manual pages | sdk/dotnet/map/operations/ProductFamilies.md; Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs; Models/Product.cs |
| Customers · ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Reference string required; CustomerResponse.Customer (customer) required, Customer.Id (id) int? | B RawError, no pagination | sdk/dotnet/map/operations/Customers.md |
| Customers · CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Body CreateCustomerRequest?; Customer (customer) required CreateCustomer with FirstName (first_name), LastName (last_name), Email (email) required strings and Reference (reference) string?; returns CustomerResponse | A CreateCustomerError TryGetCustomerErrorResponseModel 422 / TryGetRawError; no pagination | sdk/dotnet/map/operations/Customers.md; Models/CreateCustomer.cs |
| Subscriptions · FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Reference string?; SubscriptionResponse.Subscription (subscription), Subscription Id, Reference, Product, State, ProductPriceInCents, CurrentPeriodEndsAt, NextAssessmentAt all optional | A FindSubscriptionError TryGetNoContent 404 / TryGetRawError; no pagination | sdk/dotnet/map/operations/Subscriptions.md; Models/Subscription.cs |
| Subscriptions · CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Body CreateSubscriptionRequest?; Subscription (subscription) required CreateSubscription, ProductHandle (product_handle) string?, CustomerId (customer_id) int?, Reference (reference) string?; returns SubscriptionResponse | A CreateSubscriptionError TryGetErrorListResponseModel 422 / TryGetRawError; no pagination | sdk/dotnet/map/operations/Subscriptions.md; Models/CreateSubscription.cs |
| Subscriptions · ListSubscriptions(ListSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | CustomerId int?, Page int, PerPage int; returns list of SubscriptionResponse | B RawError; manual pages | sdk/dotnet/map/operations/Subscriptions.md; Requests/Subscriptions/ListSubscriptionsRequest.cs |

### CROSS-OPERATION INVARIANTS
| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Selected handle belongs to configured family and is offered | CreateSubscription ← ListProductsForProductFamily | subscription service validates before claiming/writing |
| CustomerId belongs to current user | CreateSubscription ← ReadCustomerByReference / CreateCustomer | subscription service uses resolved customer ID only |

Enums: interval and state use their string Value. CreateSubscription.PaymentCollectionMethod (payment_collection_method) is CollectionMethod.Remittance (wire `remittance`) for Relationship Invoicing or Invoice (`invoice`) for legacy Statements, selected from ReadSite; Automatic (`automatic`) and Prepaid (`prepaid`) are not used. Source: sdk/dotnet/src/MaxioAdvancedBilling/Models/Enums/CollectionMethod.cs. ReceivesInvoiceEmails (receives_invoice_emails) string? is `false`. Subscription.Currency (currency) string? is returned to the caller. Client: BasicAuth Username = Maxio:ApiKey, Password = x; Production.Us.Site = Maxio:Subdomain; optional Production.Us.BaseUrl = Maxio:BaseUrl. Customer and subscription references are application supplied; neither write exposes an idempotency request key.

## 3. Trap notes
- Client lifetimes and DNS rotation affect service availability. MUST load maxio-advanced-billing:dotnet-client-initialization
- Credential source validation affects startup. MUST load maxio-advanced-billing:dotnet-authentication
- Request record and response envelope affect calls. MUST load maxio-advanced-billing:dotnet-calling-endpoints
- Nullable, required and enum shapes affect data. MUST load maxio-advanced-billing:dotnet-models
- Typed and untyped errors need a common boundary. MUST load maxio-advanced-billing:dotnet-error-handling
- Timeout, retries, partial pages and logging affect safety. MUST load maxio-advanced-billing:dotnet-configuration-resilience
- Failure injection must exercise real SDK transport. MUST load maxio-advanced-billing:dotnet-testing

## 4. REQUIRED READING
- maxio-advanced-billing:dotnet-client-initialization · client
- maxio-advanced-billing:dotnet-authentication · client
- maxio-advanced-billing:dotnet-calling-endpoints · calls
- maxio-advanced-billing:dotnet-models · models
- maxio-advanced-billing:dotnet-error-handling · boundary
- maxio-advanced-billing:dotnet-configuration-resilience · timeout, pagination, logging
- maxio-advanced-billing:dotnet-testing · tests

A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS
| Concern | Decision |
| --- | --- |
| Credential fail-fast | Validate Maxio:ApiKey, Maxio:Subdomain and Maxio:ProductFamilyHandle on startup; x is the SDK's documented Basic password. |
| Secret sourcing and rotation | IConfiguration/user-secrets; singleton captures settings on resolution; restart after rotation. |
| Total timeout | SDK attempts 10s; no retries; a linked 15s token bounds each call. |
| Write retry ownership | No automatic write retries; only explicit reconciliation. |
| Idempotency and ambiguous writes | Durable primary-key claims predate both writes; reference lookup resolves unknown outcomes. Unresolved claims stay blocked. |
| Observability | Log status and exception type, no bodies or credential values. The scoped generated error models do not declare a provider correlation ID. |
| Sensitive data | Customer name/email present: explicitly set LoggerFactory and disable body logs. No form bodies sent. |
| Environment | Production US https://{site}.chargify.com, EU https://{site}.ebilling.maxio.com; Ebb US/EU https://events.chargify.com/{site}. Scope uses Production US; sandbox site supplied by configuration; optional BaseUrl overrides verbatim. |
| Duplicate prevention | Database primary keys on customer and user/plan subscription claims. SQL production; in-memory only for local testing. |
| Partial results | Expose truncation when page cap reached. |
| Unknown outcomes | Keep pending claim and reconcile by reference; never repeat an uncertain write. |

### DUPLICATE CLAIMS
| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| CreateCustomer | Catalog database primary key | duplicate primary key | SubscriptionService.TryClaim catches DbUpdateException or in-memory duplicate ArgumentException | SubscriptionService.TryClaim → SubscriptionService.EnsureCustomer (CreateCustomer) |
| CreateSubscription | Catalog database primary key | duplicate primary key | SubscriptionService.TryClaim catches DbUpdateException or in-memory duplicate ArgumentException | SubscriptionService.TryClaim → SubscriptionService.Subscribe (CreateSubscription) |

### PAGED READS
| Read | What caps it | How caller learns answer was cut short | Where in the code |
| --- | --- | --- | --- |
| ListProductsForProductFamily | 20 pages of 200 | truncated response flag; refuse writes against incomplete set | SubscriptionService.Plans |
| ListSubscriptions | 20 pages of 200 | truncated response flag | SubscriptionService.Mine |

### UNKNOWN OUTCOMES
| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| CreateCustomer | ReadCustomerByReference | persisted customer reference | SubscriptionService.EnsureCustomer catch and SubscriptionService.ReconcilePending | BillingRecoveryTests.LostWriteResponseIsReconciledWithoutASecondWrite (customer case) |
| CreateSubscription | FindSubscription | persisted subscription reference | SubscriptionService.Subscribe catch and SubscriptionService.ReconcilePending | BillingRecoveryTests.LostWriteResponseIsReconciledWithoutASecondWrite (subscription case); BillingRecoveryTests.PendingWriteIsReconciledByTheBackgroundPass |

## 6. Assumptions & Blockers
One subscription per user and plan; a repeated request returns the existing subscription. A pending unknown claim is never automatically released merely because a lookup misses; BillingReconciler periodically looks it up. Production requires migrated durable SQL storage; development in-memory data is intentionally ephemeral. A user without a first/last name uses their Identity username for required customer name fields. Billing uses remittance or invoice collection and disables provider invoice emails; the site's invoicing architecture is read from ReadSite.

## 7. Source labels
All SDK paths above are relative to the plugin root; application choices are the decisions in section 5.
