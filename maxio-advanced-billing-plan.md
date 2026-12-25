# Maxio integration plan

## 1. Scope & sequence

1. Configure the SDK and credentials; list the configured family's products with `ProductFamilies.ListProductsForProductFamily`.
2. Resolve the signed-in Identity user, claim customer creation, and use `Customers.ReadCustomerByReference` / `CreateCustomer`.
3. Validate the requested product against the list, claim enrollment, then `Subscriptions.CreateSubscription`; reconcile with `FindSubscription`.
4. Return account subscriptions using `Customers.ListCustomerSubscriptions` and the provider's current data.

## 2. CONTRACT SHEET

Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.

Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

| Controller and signature | Request and body used | Response fields | Errors | Source |
| --- | --- | --- | --- | --- |
| `Sites.ReadSite(RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | no request | `SiteResponse.Site` (site): `RelationshipInvoicingEnabled` (relationship_invoicing_enabled), `Test` (test), `Currency` (currency) | B `RawError`, status + raw accessors | `sdk/dotnet/map/operations/Sites.md`; `Models/SiteResponse.cs`; `Models/Site.cs` |
| `ProductFamilies.ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `ProductFamilyId: string` required, `Page: int`, `PerPage: int`; family id accepts `handle:` prefix; 200 max per page | `IReadOnlyList<ProductResponse>`; `Product` (product): `Handle` (handle), `Name` (name), `PriceInCents` (price_in_cents), `Interval` (interval), `IntervalUnit` (interval_unit), `ArchivedAt` (archived_at) | A `ListProductsForProductFamilyError`: `TryGetString` 404, `TryGetRawError` | `sdk/dotnet/map/operations/ProductFamilies.md`; `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `Models/Product.cs` |
| `Customers.ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Reference: string` required | `CustomerResponse.Customer` (customer), `Customer.Id` (id) | B `RawError`, status + raw accessors | `sdk/dotnet/map/operations/Customers.md`; `Models/Customer.cs` |
| `Customers.CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Body: CreateCustomerRequest?`; `Customer` (customer): required `CreateCustomer`; `FirstName` (first_name), `LastName` (last_name), `Email` (email) required strings; `Reference` (reference) optional string, used as unique app reference | `CustomerResponse.Customer.Id` | A `CreateCustomerError`: `TryGetCustomerErrorResponseModel` 422, `TryGetRawError` | `sdk/dotnet/map/operations/Customers.md`; `Models/CreateCustomer.cs`; `Api/Customers.cs` |
| `Customers.ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `CustomerId: int` required | `IReadOnlyList<SubscriptionResponse>` | B `RawError`, status + raw accessors | `sdk/dotnet/map/operations/Customers.md` |
| `Subscriptions.CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Body: CreateSubscriptionRequest?`; `Subscription` (subscription): required `CreateSubscription`; `ProductHandle` (product_handle), `CustomerId` (customer_id), `Reference` (reference), `PaymentCollectionMethod` (payment_collection_method) optional but product and customer required semantically; use remittance for relationship invoicing and invoice for legacy, omit payment data, dates, price overrides | `SubscriptionResponse.Subscription` (subscription): `Id` (id), `State` (state), `ProductPriceInCents` (product_price_in_cents), `CurrentPeriodEndsAt` (current_period_ends_at), `NextAssessmentAt` (next_assessment_at), `Product` (product), `Currency` (currency), `Reference` (reference) | A `CreateSubscriptionError`: `TryGetErrorListResponseModel` 422, `TryGetRawError` | `sdk/dotnet/map/operations/Subscriptions.md`; `Models/CreateSubscription.cs`; `Models/Subscription.cs`; `Api/Subscriptions.cs`; `Models/Enums/CollectionMethod.cs` |
| `Subscriptions.FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Reference: string?` | `SubscriptionResponse.Subscription` | A `FindSubscriptionError`: `TryGetNoContent` 404, `TryGetRawError` | `sdk/dotnet/map/operations/Subscriptions.md` |

`IntervalUnit`: day, month. `CollectionMethod`: automatic, remittance, prepaid, invoice. Subscription states are open string enums; preserve `Value`, including unknown values. `ServerEnvironment.Us` and `.Eu` are available; scope operations use Production. Basic auth uses API key as username and `x` as password. Default Production US base URL is `https://{site}.chargify.com`; EU is `https://{site}.ebilling.maxio.com`. Ebb is `https://events.chargify.com/{site}` for both, unused. Override `Server.Production.Us.BaseUrl` or set `Site`.

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Requested handle must be in configured family's offered products | `CreateSubscription` ← `ListProductsForProductFamily` | Enrollment validates the full list before claiming or writing |

## 3. Trap notes

- Configuration: request timeouts and retried verbs can multiply latency and resend writes. MUST load maxio-advanced-billing:dotnet-configuration-resilience.
- Authentication and singleton initialization can postpone configuration failures and retain old secrets. MUST load maxio-advanced-billing:dotnet-authentication and maxio-advanced-billing:dotnet-client-initialization.
- Endpoint and model wrappers can hide required fields and envelope values. MUST load maxio-advanced-billing:dotnet-calling-endpoints and maxio-advanced-billing:dotnet-models.
- Errors include transport, typed, raw, and response decoding failures. MUST load maxio-advanced-billing:dotnet-error-handling.
- Network failure after a write needs a realistic transport test. MUST load maxio-advanced-billing:dotnet-testing.

## 4. REQUIRED READING

- maxio-advanced-billing:dotnet-client-initialization — client construction.
- maxio-advanced-billing:dotnet-authentication — credentials.
- maxio-advanced-billing:dotnet-calling-endpoints — operations.
- maxio-advanced-billing:dotnet-models — models.
- maxio-advanced-billing:dotnet-error-handling — error boundary.
- maxio-advanced-billing:dotnet-configuration-resilience — retries, pagination, logging, server.
- maxio-advanced-billing:dotnet-testing — transport tests.

A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| Concern | Decision |
| --- | --- |
| Credential fail-fast | Bind `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, `Maxio:BaseUrl`; reject missing required values at startup. |
| Secret sourcing & rotation | Configuration includes user secrets and environment mapping; singleton captures settings at construction, restart on rotation. |
| Total timeout | Disable SDK retries, 15-second attempt limit; endpoint deadline is 45 seconds, with a separate 15-second reconciliation read after an interrupted write. |
| Write retries | No SDK retries on either write. |
| Idempotency | Neither operation request exposes a key; claim in the application's database before each write, reconcile by application reference. The generated header is not a key. |
| Observability | Log operational failures and status without body or secrets; do not expose provider payloads to users. |
| Sensitive data | Customer identity is personal data; explicit logger factory, request bodies disabled. No forms are sent. |
| Environment | US Production server group for sandbox site; optional BaseUrl replaces it verbatim. No sandbox enum exists. Ebb is unused. Deployment selects the site. |
| Concurrency | Database primary-key claims before calls, scoped by configured site and user; store owns both writes. |
| Partial results | Family list has an explicit truncation flag; refuse enrollment validation if truncated. |
| Unknown outcomes | Keep uncertain claims and look up their reference during account reads and repeated enrollments. Never resend an uncertain create. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| Customer | Catalog database claim keyed by user | primary-key constraint | `SubscriptionService.Claim` save conflict handler | `SubscriptionService.Claim` → `SubscriptionService.EnsureCustomer` / `Customers.CreateCustomer` |
| Subscription | Catalog database claim keyed by user and plan | primary-key constraint | `SubscriptionService.Claim` save conflict handler | `SubscriptionService.Claim` → `SubscriptionService.Subscribe` / `Subscriptions.CreateSubscription` |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| Family products | 100 pages of 200 | `truncated` and enrollment refuses an incomplete list | `SubscriptionService.Plans` |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| Customer | `ReadCustomerByReference` | persisted customer reference | `SubscriptionService.EnsureCustomer` catch and subsequent `EnsureCustomer` / `Mine` | `SubscriptionRecoveryTests.LostCustomerAndSubscriptionResponsesAreReconciledWithoutResending` |
| Subscription | `FindSubscription` | persisted enrollment reference | `SubscriptionService.Subscribe` catch and subsequent `Subscribe` / `Mine` | `SubscriptionRecoveryTests.LostCustomerAndSubscriptionResponsesAreReconciledWithoutResending`; `UnknownSubscriptionRemainsPendingAndIsNeverResent` |

## 6. Assumptions & Blockers

- Sandbox in-memory storage is explicitly ephemeral as requested. Durable SQL database and migration are required for production and cross-process claims.
- Live sandbox validation rejected automatic collection with no payment method; select invoice/remittance based on the site's invoicing architecture. This creates an amount due without charging a card. Development writes require `Site.Test` to be true.
- Provider lookup consistency is UNVERIFIED. An unresolved write remains pending; never infer that a 404 proves the write did not occur.
- The SDK is distributed with the plugin, not NuGet; builds require the plugin's SDK project to be available.

## 7. Source labels

Sources are plugin-relative SDK paths in the contract table. Application persistence and reconciliation decisions above are application design.
