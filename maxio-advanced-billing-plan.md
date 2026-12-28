# Maxio Advanced Billing integration plan

## 1. Scope and sequence

1. Configure the SDK and claims store; list family products with `ListProductsForProductFamily`.
2. Resolve customer via `ReadCustomerByReference`; claim and call `CreateCustomer` if absent.
3. Validate the requested handle against that family listing; claim and call `CreateSubscription`, reconcile with `FindSubscription`.
4. List owned subscriptions using `ReadCustomerByReference` and `ListSubscriptions`.

## 2. CONTRACT SHEET

Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter, built with an object initializer using the record's own property names; an operation with no inputs takes none.
Every SDK type is fully-qualified with the namespace implied by its own source path, not a neighbouring type's namespace.

| Controller · signature | Request / body used | Response used | Error / paging | Source (under plugin `sdk/dotnet/`) |
| --- | --- | --- | --- | --- |
| ProductFamilies · `ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `ProductFamilyId: string` required (handle prefixed `handle:`); `Page: int`, `PerPage: int` optional | `IReadOnlyList<ProductResponse>` → `Product` (required): `Id`, `Handle`, `Name`, `PriceInCents`, `Interval`, `IntervalUnit`, `ArchivedAt` | A `ListProductsForProductFamilyError.TryGetString` (404), raw fallback; manual page/per_page, max 200 | `map/operations/ProductFamilies.md`, `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`, `Models/ProductResponse.cs`, `Models/Product.cs` |
| Customers · `ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Reference: string` required | `CustomerResponse.Customer` required → `Id`, `Reference` | B `RawError`; no paging | `map/operations/Customers.md`, `Requests/Customers/ReadCustomerByReferenceRequest.cs`, `Models/CustomerResponse.cs`, `Models/Customer.cs` |
| Customers · `CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Body: CreateCustomerRequest?`; `customer` required `CreateCustomer` with `first_name`, `last_name`, `email` required strings; `reference` optional string | `CustomerResponse.Customer` → `Id`, `Reference` | A `CreateCustomerError.TryGetCustomerErrorResponseModel` (422), raw fallback; no paging; no caller-supplied idempotency key | `map/operations/Customers.md`, `Requests/Customers/CreateCustomerOperationRequest.cs`, `Models/CreateCustomerRequest.cs`, `Models/CreateCustomer.cs` |
| Subscriptions · `CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Body: CreateSubscriptionRequest?`; `subscription` required `CreateSubscription` with optional `product_handle`, `customer_id`, `reference`, `payment_collection_method`; remaining optional fields omitted | `SubscriptionResponse.Subscription` nullable → `Id`, `Product`, `ProductPriceInCents`, `State`, `NextAssessmentAt`, `CurrentPeriodEndsAt`, `Currency`, `Reference`, `PaymentCollectionMethod` | A `CreateSubscriptionError.TryGetErrorListResponseModel` (422), raw fallback; no paging; no caller-supplied idempotency key | `map/operations/Subscriptions.md`, `Requests/Subscriptions/CreateSubscriptionOperationRequest.cs`, `Models/CreateSubscriptionRequest.cs`, `Models/CreateSubscription.cs`, `Models/Subscription.cs` |
| Subscriptions · `FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Reference: string?` | `SubscriptionResponse.Subscription` nullable | A `FindSubscriptionError.TryGetNoContent` (404), raw fallback; no paging | `map/operations/Subscriptions.md`, `Requests/Subscriptions/FindSubscriptionRequest.cs`, `Models/SubscriptionResponse.cs` |
| Subscriptions · `ListSubscriptions(ListSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `CustomerId: int?`, `Page: int`, `PerPage: int` | `IReadOnlyList<SubscriptionResponse>` → subscription fields above | B `RawError`; manual page/per_page, max 200 | `map/operations/Subscriptions.md`, `Requests/Subscriptions/ListSubscriptionsRequest.cs` |

Cross-operation invariants:

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Selected product handle must be in configured family's offered products | `CreateSubscription` ← `ListProductsForProductFamily` | Before creating the claim and provider subscription |
| Customer ID must belong to caller's reference | `CreateSubscription` ← `ReadCustomerByReference` / `CreateCustomer` | Customer resolution before write |

Enums: `IntervalUnit` values `day`, `month` and open unknown values; `SubscriptionState` is open and exposes its wire value. Client: `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBillingClientOptions)`, BasicAuth username API key, password `x`; default `Us`, Production site variable or explicit BaseUrl. Source: `sdk-map.md`, `Models/Enums/IntervalUnit.cs`, `Models/Enums/SubscriptionState.cs`.

`CollectionMethod` is open; known values are `automatic`, `remittance`, `prepaid`, `invoice`. Remittance is used for current Relationship Invoicing without a card. Source: `Models/Enums/CollectionMethod.cs` and `Models/CreateSubscription.cs`. Sandbox automatic collection returned 422 due to no payment method; remittance succeeded in the sandbox.

## 3. Trap notes

- Client setup: environment versus server override selection can route traffic to the wrong host. **MUST load maxio-advanced-billing:dotnet-client-initialization** and **MUST load maxio-advanced-billing:dotnet-authentication**.
- Reads and writes: generated request envelopes and response nullability affect accepted calls. **MUST load maxio-advanced-billing:dotnet-calling-endpoints** and **MUST load maxio-advanced-billing:dotnet-models**.
- Error responses and ambiguous writes need distinct handling. **MUST load maxio-advanced-billing:dotnet-error-handling**.
- Timeout, retry, pagination and logging behavior can affect correctness and data exposure. **MUST load maxio-advanced-billing:dotnet-configuration-resilience**.
- SDK test stubs must meet its authentication and response-shape requirements. **MUST load maxio-advanced-billing:dotnet-testing**.

## 4. REQUIRED READING

- maxio-advanced-billing:dotnet-client-initialization · client setup
- maxio-advanced-billing:dotnet-authentication · credentials
- maxio-advanced-billing:dotnet-calling-endpoints · requests
- maxio-advanced-billing:dotnet-models · models
- maxio-advanced-billing:dotnet-error-handling · errors
- maxio-advanced-billing:dotnet-configuration-resilience · resilience and paging
- maxio-advanced-billing:dotnet-testing · stubs

A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| Concern | Decision |
| --- | --- |
| Credential fail-fast | Bind `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, `Maxio:BaseUrl`; reject missing required configuration at startup. |
| Secret sourcing and rotation | User secrets in development, configuration provider in deployment; singleton captures settings until restart. |
| Timeout | Eight-second attempt, one read retry, total call cancellation budget 20 seconds; writes never retry. |
| Retry | One retry for reads, `MaxRetries=0` per write. |
| Idempotency / uncertain outcomes | Neither write supplies an idempotency key. Persist claims before writes; lookup stable references after uncertainty. Never resend a pending write merely because lookup returned 404. |
| Observability | Log SDK failure type and HTTP status without secrets or bodies. The declared write-error models expose no provider correlation ID. |
| Sensitive data | Customer email and name are personal data; disable request body logging and set logger factory explicitly. No form bodies used. |
| Environment | Production group used, Us by default or configured BaseUrl; Ebb unused. SDK has Us and Eu, not sandbox; sandbox site credentials/subdomain determine target. |
| Duplicate concurrency | Primary-key claims in existing catalog database reject concurrent creation; in-memory database is process-local and volatile. |
| Partial results | Paginated endpoints expose truncation; never validate a selection against an incomplete list. |
| Unknown outcomes | Keep claims pending and reconcile by reference; if not found, report pending for investigation, never automatically resend. |
| Missing local records | Look up customer by stable user reference at provider; read subscriptions from provider. |

### DUPLICATE CLAIMS

| Write | Where claim stored | Rejection | Catch | Where in code |
| --- | --- | --- | --- | --- |
| CreateCustomer | Catalog database primary key per user | duplicate primary key | `TryClaim` database update / in-memory duplicate exception | `TryClaim`, then `EnsureCustomer` → `Customers.CreateCustomer` |
| CreateSubscription | Catalog database primary key per user and plan | duplicate primary key | `TryClaim` database update / in-memory duplicate exception | `TryClaim`, then `Subscribe` → `Subscriptions.CreateSubscription` |

### PAGED READS

| Read | Cap | Truncation indication |
| --- | --- | --- |
| ListProductsForProductFamily | 10 pages × 200 | response flag; refuse writes if incomplete |
| ListSubscriptions | 10 pages × 200 | response flag |

## 6. Assumptions and blockers

One subscription per user and plan is the idempotency scope. Identity user ID is stable with a durable Identity store; in-memory reset creates new user IDs and loses claims. A claim left pending after a crash is deliberately not retried without reconciliation. The SQL-backed claim table needs a migration. No plan IDs or site-specific values are compiled into application configuration.

## 7. Source labels

Contracts cite plugin-relative map/source above. Application decisions are YOUR CALL — not in the map. Reference lookup consistency is UNVERIFIED; a missing result never authorizes resending an ambiguous write.
