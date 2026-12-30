# Maxio integration plan

## 1. Scope and sequence

1. Configure the generated client, secret binding and durable claims.
2. Offer plans using `ProductFamilies.ListProductsForProductFamily`.
3. Claim and create a customer with `Customers.ReadCustomerByReference` and `Customers.CreateCustomer`.
4. Read the site invoicing architecture with `Sites.ReadSite`, then claim and enroll with `Subscriptions.FindSubscription` and `Subscriptions.CreateSubscription` using invoice/remittance collection.
5. Read the account from `Subscriptions.ListSubscriptions`, validate failure handling and exercise the sandbox.

## 2. CONTRACT SHEET

Signatures are generated code, verbatim: each operation with inputs takes ONE request record as its first parameter, constructed with an object initializer; no-input operations take none.
Every SDK type is fully qualified by the namespace implied by its own source path.

| Controller · signature | Request and body | Response and error | Source |
| --- | --- | --- | --- |
| `ProductFamilies.ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: `ProductFamilyId: string` required, `Page: int`, `PerPage: int`, `IncludeArchived: bool?`. Handle uses `handle:` prefix; page starts at 1, max size 200. | `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>`, required `Product`; product `id`, `handle`, `name`, `price_in_cents`, `interval`, `interval_unit`, `archived_at`. Case A `ListProductsForProductFamilyError`: `TryGetString` 404, `TryGetRawError` fallback. | `sdk/dotnet/map/operations/ProductFamilies.md`, `sdk/dotnet/src/MaxioAdvancedBilling/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`, `Models/Product.cs` |
| `Customers.ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`: `Reference: string` required. | `MaxioAdvancedBilling.Models.CustomerResponse` required `Customer`; `Customer.id`, `reference`; Case B `MaxioAdvancedBilling.Core.ErrorResponse.RawError`. | `sdk/dotnet/map/operations/Customers.md`, `sdk/dotnet/src/MaxioAdvancedBilling/Models/Customer.cs` |
| `Customers.CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest.Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?`; body requires `Customer (customer): MaxioAdvancedBilling.Models.CreateCustomer`; requires `FirstName (first_name): string`, `LastName (last_name): string`, `Email (email): string`; `Reference (reference): string?`. | `MaxioAdvancedBilling.Models.CustomerResponse`; Case A `MaxioAdvancedBilling.Errors.CreateCustomerError`: `TryGetCustomerErrorResponseModel` 422, `TryGetRawError` fallback. | `sdk/dotnet/map/operations/Customers.md`, `sdk/dotnet/src/MaxioAdvancedBilling/Models/CreateCustomer.cs` |
| `Subscriptions.FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest.Reference: string?`. | `MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription (subscription): Subscription?`; Case A `MaxioAdvancedBilling.Errors.FindSubscriptionError`: `TryGetNoContent` 404, `TryGetRawError` fallback. | `sdk/dotnet/map/operations/Subscriptions.md` |
| `Subscriptions.CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest.Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?`; body requires `Subscription (subscription): MaxioAdvancedBilling.Models.CreateSubscription`; `ProductHandle (product_handle): string?` or `ProductId (product_id): int?`; `CustomerId (customer_id): int?` or `CustomerReference (customer_reference): string?` or attributes; `Reference (reference): string?`. The integration supplies product handle, customer ID, reference. No card data is sent. | `MaxioAdvancedBilling.Models.SubscriptionResponse`; Case A `MaxioAdvancedBilling.Errors.CreateSubscriptionError`: `TryGetErrorListResponseModel` 422, `TryGetRawError` fallback. Subscription fields `id`, `state`, `product_price_in_cents`, `current_period_ends_at`, `product`, `customer`. | `sdk/dotnet/map/operations/Subscriptions.md`, `sdk/dotnet/src/MaxioAdvancedBilling/Models/CreateSubscription.cs`, `Models/Subscription.cs` |
| `Subscriptions.ListSubscriptions(ListSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.ListSubscriptionsRequest`: `CustomerId: int?`, `Page: int`, `PerPage: int`. | `IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>`; Case B raw error. | `sdk/dotnet/map/operations/Subscriptions.md`, `sdk/dotnet/src/MaxioAdvancedBilling/Requests/Subscriptions/ListSubscriptionsRequest.cs` |
| `Sites.ReadSite(RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | No request. | `MaxioAdvancedBilling.Models.SiteResponse.Site (site)` required; `RelationshipInvoicingEnabled (relationship_invoicing_enabled): bool?`; Case B raw error. | `sdk/dotnet/map/operations/Sites.md`, `sdk/dotnet/src/MaxioAdvancedBilling/Models/Site.cs` |

`MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance` is `remittance` for Relationship Invoicing; `CollectionMethod.Invoice` is `invoice` for legacy Statements. Returned `SubscriptionState` and `IntervalUnit` are open string enums and retain their wire values. Source: `sdk/dotnet/src/MaxioAdvancedBilling/Models/Enums/CollectionMethod.cs`.

Client: `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions)`, `MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials.Username` is the API key, password is `x`. All above operations use `Production`. Source: `sdk/dotnet/sdk-map.md`.

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Requested handle must be in configured family’s offered unarchived plans | `CreateSubscription` ← `ListProductsForProductFamily` | Before `CreateSubscription` |
| Customer ID must belong to the authenticated user's reference | `CreateSubscription` ← `ReadCustomerByReference`/`CreateCustomer` | Before `CreateSubscription` |

## 3. Trap notes

- Client construction and secret sourcing have lifecycle traps. **MUST load maxio-advanced-billing:dotnet-client-initialization**, **MUST load maxio-advanced-billing:dotnet-authentication**.
- Request envelopes and enum values can be misread. **MUST load maxio-advanced-billing:dotnet-calling-endpoints**, **MUST load maxio-advanced-billing:dotnet-models**.
- Error bodies and success-body drift affect error handling. **MUST load maxio-advanced-billing:dotnet-error-handling**.
- Retry, deadline, logging and pagination choices affect duplicates and completeness. **MUST load maxio-advanced-billing:dotnet-configuration-resilience**.
- Failure tests must operate through the SDK’s HTTP seam. **MUST load maxio-advanced-billing:dotnet-testing**.

## 4. REQUIRED READING

`maxio-advanced-billing:dotnet-client-initialization` · client setup
`maxio-advanced-billing:dotnet-authentication` · authentication
`maxio-advanced-billing:dotnet-calling-endpoints` · requests
`maxio-advanced-billing:dotnet-models` · models
`maxio-advanced-billing:dotnet-error-handling` · error boundary
`maxio-advanced-billing:dotnet-configuration-resilience` · retries, timeouts, logs, pages
`maxio-advanced-billing:dotnet-testing` · SDK tests

A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| Concern | Decision |
| --- | --- |
| Credential fail-fast | Validate `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle` at startup. |
| Secret sourcing & rotation | Configuration/user-secrets; singleton client captures options at first resolution; rotation requires restart. |
| Total timeout | 5 seconds per attempt and 15-second request budget; one retry for reads. Ambiguous writes have an additional independent 15-second reconciliation budget. |
| Retry | Reads retain one retry; create calls use `MaxRetries = 0`. |
| Idempotency | Neither create request record has a caller idempotency key; use durable claims plus reference reconciliation. |
| Observability | SDK request logs show operation, redacted query, status and duration; application logs exception type and provider status. Provider correlation IDs are not currently extracted. |
| Sensitive data | Customer names/email; explicit logger factory, request body logging disabled and sensitive keys redacted. |
| Environment | SDK declares Us/Eu, not sandbox; both `Production` and `Ebb` server groups exist. Only `Production` is used; target the configured sandbox site and allow explicit BaseUrl override. |
| Duplicate prevention | Database primary-key claims precede provider writes; in-memory demo is process-local as explicitly accepted by the task. |
| Partial results | Return truncation information for bounded page walks. |
| Unknown outcomes | Preserve unknown claim; retry lookup by reference without repeating the write. |
| Missing local records | Query provider by authenticated user’s stable reference before returning empty. |

### DUPLICATE CLAIMS

| Write | Where claim is stored | What rejects second | Where caught | Where in code |
| --- | --- | --- | --- | --- |
| Customer | Catalog database | primary key | `SubscriptionBillingService.Claim` | `Claim` → `EnsureCustomer` |
| Subscription | Catalog database | primary key | `SubscriptionBillingService.Claim` | `Claim` → `Subscribe` |

### PAGED READS

| Read | Cap | Caller indication | Where in code |
| --- | --- | --- | --- |
| Family products | 20 pages | `truncated` | `SubscriptionBillingService.Plans` |
| Customer subscriptions | 20 pages | `truncated` | `SubscriptionBillingService.MySubscriptions` |

### UNKNOWN OUTCOMES

| Write | Re-read | Reference | Where in code | Failure test |
| --- | --- | --- | --- | --- |
| Customer | `ReadCustomerByReference` | site and user derived reference | `SubscriptionBillingService.EnsureCustomer` catch and subsequent lookup | `SubscriptionBillingTests.ReconcilesBothWritesWhenConnectionFailsAfterProviderCommits`, `UnresolvedCustomerWriteRetainsClaimAndIsNotSentAgain` |
| Subscription | `FindSubscription` | site, user, family and plan derived reference | `SubscriptionBillingService.Subscribe` catch and subsequent lookup | `SubscriptionBillingTests.ReconcilesBothWritesWhenConnectionFailsAfterProviderCommits` |

## 6. Assumptions & Blockers

- Identity email/name and user ID are resolved from the authenticated username. The application has no profile first/last name; initial customer name derives from the account name.
- The user accepts that demo in-memory state and seeded identity IDs do not survive restart; SQL Server deployment uses durable claims.
- The bundled SDK is an external project reference and requires this plugin to be installed on the build machine.

## 7. Source labels

SDK contract references above are relative to the installed plugin root. Provider lookup visibility after an ambiguous write is **UNVERIFIED**; an unresolved claim remains blocked until reconciled.
