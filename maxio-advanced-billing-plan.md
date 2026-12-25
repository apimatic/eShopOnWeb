# Maxio integration plan

## Scope & sequence

1. Configure the SDK and credentials; list the configured family’s products.
2. Claim customer creation, resolve by reference or create the customer; claim enrollment, resolve by reference or create the subscription.
3. List the current customer’s subscriptions; expose authenticated API endpoints and verify behavior.

## CONTRACT SHEET

Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

| Controller and method | Request and body used | Response, errors, paging | Source |
| --- | --- | --- | --- |
| ProductFamilies.ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest: required string ProductFamilyId; int Page, PerPage | IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>, Product (product), fields Id, Handle, Name, PriceInCents, Interval, IntervalUnit, ArchivedAt; case A ListProductsForProductFamilyError TryGetString (404), TryGetRawError; manual pages | sdk/dotnet/map/operations/ProductFamilies.md; Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs; Models/ProductResponse.cs; Models/Product.cs |
| Sites.ReadSite(RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | No request record | MaxioAdvancedBilling.Models.SiteResponse.Site (site), Currency (currency), RelationshipInvoicingEnabled (relationship_invoicing_enabled), Test (test); case B RawError; no paging | sdk/dotnet/map/operations/Sites.md; Models/SiteResponse.cs; Models/Site.cs |
| Customers.ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest: required string Reference | MaxioAdvancedBilling.Models.CustomerResponse.Customer (customer), Customer.Id, Reference; case B RawError; no paging | sdk/dotnet/map/operations/Customers.md; Models/CustomerResponse.cs; Models/Customer.cs |
| Customers.CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest.Body: MaxioAdvancedBilling.Models.CreateCustomerRequest with required Customer (customer): MaxioAdvancedBilling.Models.CreateCustomer with required FirstName (first_name), LastName (last_name), Email (email), optional Reference (reference), all strings | CustomerResponse.Customer.Id; case A CreateCustomerError TryGetCustomerErrorResponseModel (422), TryGetRawError; no paging; no caller idempotency key | sdk/dotnet/map/operations/Customers.md; Models/CreateCustomerRequest.cs; Models/CreateCustomer.cs |
| Customers.ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest: required int CustomerId | IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>; case B RawError; no paging described | sdk/dotnet/map/operations/Customers.md |
| Subscriptions.CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest.Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest with required Subscription (subscription): MaxioAdvancedBilling.Models.CreateSubscription with optional ProductHandle (product_handle), CustomerId (customer_id), Reference (reference) | MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription (subscription), fields Id, Product, ProductPriceInCents, State, NextAssessmentAt, CurrentPeriodEndsAt, Currency, Reference; case A CreateSubscriptionError TryGetErrorListResponseModel (422), TryGetRawError; no paging; no caller idempotency key | sdk/dotnet/map/operations/Subscriptions.md; Models/CreateSubscriptionRequest.cs; Models/CreateSubscription.cs; Models/Subscription.cs |
| Subscriptions.FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest: optional string Reference | SubscriptionResponse.Subscription; case A FindSubscriptionError TryGetNoContent (404), TryGetRawError; no paging | sdk/dotnet/map/operations/Subscriptions.md; Requests/Subscriptions/FindSubscriptionRequest.cs |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Submitted plan handle must be in the configured family's offered products | CreateSubscription ← ListProductsForProductFamily | Enrollment service before claim and create |

Client: MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBillingClientOptions); BasicAuth with API key username and password `x`. ServerEnvironment.Us; Production.Us.Site from Maxio:Subdomain; optional Production.Us.BaseUrl from Maxio:BaseUrl. SDK servers: Production Us `https://{site}.chargify.com`, Eu `https://{site}.ebilling.maxio.com`; Ebb Us/Eu `https://events.chargify.com/{site}`. The scope uses Production only; sandbox is selected by site credentials/subdomain. Sources: sdk/dotnet/sdk-map.md; dotnet-authentication skill.

CollectionMethod values used: `Remittance` (`remittance`) on relationship-invoicing sites; `Invoice` (`invoice`) on legacy sites. Other values are `Automatic` (`automatic`) and `Prepaid` (`prepaid`). Source: sdk/dotnet/src/MaxioAdvancedBilling/Models/Enums/CollectionMethod.cs. `SubscriptionBilling.ReadPlans` uses the site currency and invoicing architecture; `Subscribe` rejects an omitted architecture and selects manual collection.

## Trap notes

| Step | Hazard |
| --- | --- |
| Client | Client lifetime and DNS rotation affect availability. MUST load maxio-advanced-billing:dotnet-client-initialization |
| Auth | Missing credential parts fail only on request. MUST load maxio-advanced-billing:dotnet-authentication |
| Calls | Response envelopes and request records require care. MUST load maxio-advanced-billing:dotnet-calling-endpoints |
| Models | Open enums and required response properties have special handling. MUST load maxio-advanced-billing:dotnet-models |
| Errors | Error response and transport failures differ. MUST load maxio-advanced-billing:dotnet-error-handling |
| Resilience | Retry and timeout boundaries can duplicate writes. MUST load maxio-advanced-billing:dotnet-configuration-resilience |
| Tests | SDK transport stubs need realistic payloads. MUST load maxio-advanced-billing:dotnet-testing |

## REQUIRED READING

All seven skills named in Trap notes, before implementation.

A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## PRODUCTION READINESS

| Concern | Decision |
| --- | --- |
| Credentials | Bind Maxio section and refuse startup for blank ApiKey, Subdomain or ProductFamilyHandle. |
| Secret rotation | User-secrets in development, configuration provider in deployments; singleton captures at first resolution, restart to rotate. |
| Timeout | Disable retries; per-attempt 10 seconds, total per SDK call 10 seconds. |
| Write retries | None; both writes require reconciliation after ambiguous outcomes. |
| Idempotency | Neither write has a caller key. `SubscriptionBilling.ClaimKey` scopes database claims to the configured subdomain and user; claim before sending and reconcile using references; never resend an unknown write. |
| Observability | Log provider status and safe correlation information, no payloads or credentials. |
| Sensitive data | Customer contains personal data; request body logging disabled and explicit logger factory. |
| Environment | Production server group, Us; sandbox site credentials for testing. Ebb unused. Optional base override is literal. |
| Concurrency | Primary-key claims; the second insert is caught before any create call. SQL persistence in production, in-memory only for demo. |
| Partial results | A bounded product listing must signal truncation and refuse enrollment if incomplete. |
| Unknown outcomes | Keep claims and reconcile by stable provider references; never retry a write while outcome remains unknown. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| CreateCustomer | Catalog database | primary key | `SubscriptionBilling.Claim` catches database conflicts | `SubscriptionBilling.Claim` → `SubscriptionBilling.EnsureCustomer` |
| CreateSubscription | Catalog database | primary key | `SubscriptionBilling.Claim` catches database conflicts | `SubscriptionBilling.Claim` → `SubscriptionBilling.Subscribe` |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| ListProductsForProductFamily | 100 pages of 200 | explicit incomplete flag; enrollment refuses incomplete list | `SubscriptionBilling.ReadPlans` |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| CreateCustomer | ReadCustomerByReference | stable user reference | `SubscriptionBilling.EnsureCustomer` catch and `SubscriptionBilling.ReconcilePending` | `SubscriptionBillingTests.LostResponsesAreReconciledWithoutResendingEitherWrite` |
| CreateSubscription | FindSubscription | stable enrollment reference | `SubscriptionBilling.Subscribe` catch and `SubscriptionBilling.ReconcilePending` | `SubscriptionBillingTests.LostResponsesAreReconciledWithoutResendingEitherWrite` and `BackgroundReconciliationSettlesAnInitiallyUnknownSubscription` |

## Assumptions & Blockers

The user explicitly accepts volatile in-memory mappings in this sandbox. SQL-backed deployments require applying the migration. Lost responses were exercised against a simulated provider; reference lookup and subscription creation were exercised against the sandbox. A lost response may remain pending indefinitely if the provider cannot establish its outcome; unsafe resend is forbidden.
