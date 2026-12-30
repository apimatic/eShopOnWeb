# Maxio Advanced Billing integration plan

## 1. Scope & sequence

1. Configure the SDK and credentials; list family products with `ListProductsForProductFamily`.
2. Resolve the authenticated Identity user; claim and resolve or create a customer with `ReadCustomerByReference` and `CreateCustomer`.
3. Validate the selected handle against the complete family listing; claim and reconcile `CreateSubscription` with `FindSubscription`.
4. Display live subscription data with `ReadCustomerByReference` and `ListCustomerSubscriptions`; test concurrency, failures, authorization and sandbox flow.

## 2. CONTRACT SHEET

Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

All methods also take `MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default`; request and model types are under `MaxioAdvancedBilling.Requests.<controller>` and `MaxioAdvancedBilling.Models` respectively.

| Controller · method | Request and body | Response and errors | Paging · source |
| --- | --- | --- | --- |
| ProductFamilies · `ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `ProductFamilyId: string` required (ID or `handle:` prefix), `Page: int` default 1, `PerPage: int` default 20, max 200 | `IReadOnlyList<ProductResponse>`; `ProductResponse.Product` required; `Product` reads `id`, `name`, `handle`, `price_in_cents`, `interval`, `interval_unit`, `archived_at`, `require_credit_card`. Case A `ListProductsForProductFamilyError`: `TryGetString` 404, `TryGetRawError` fallback. | Page/per-page, end on short page, cap 100 pages. `sdk/dotnet/map/operations/ProductFamilies.md`; `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `Models/Product.cs` |
| Customers · `ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Reference: string` required | `CustomerResponse.Customer` required, `Customer.Id` optional. Case B `RawError`. | None · `sdk/dotnet/map/operations/Customers.md` |
| Customers · `CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Body: CreateCustomerRequest?`; body `Customer (customer): CreateCustomer` required; `FirstName (first_name)`, `LastName (last_name)`, `Email (email)` strings required; `Reference (reference): string?` | `CustomerResponse.Customer` required; `Customer.Id` optional. Case A `CreateCustomerError`: `TryGetCustomerErrorResponseModel` 422 (`CustomerErrorResponseModel`), `TryGetRawError` fallback. | None · `sdk/dotnet/map/operations/Customers.md`; `Models/CreateCustomer.cs` |
| Customers · `ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `CustomerId: int` required | `IReadOnlyList<SubscriptionResponse>`; Case B `RawError`. | No pagination declared · `sdk/dotnet/map/operations/Customers.md` |
| Subscriptions · `CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Body: CreateSubscriptionRequest?`; `Subscription (subscription): CreateSubscription` required; `ProductHandle (product_handle): string?`, `CustomerId (customer_id): int?`, `Reference (reference): string?`, `PaymentCollectionMethod (payment_collection_method): CollectionMethod?`. Product handle or ID and customer ID/reference/attributes are required by member documentation. Omit payment profile, coupon, import and component data. | `SubscriptionResponse.Subscription` optional; Case A `CreateSubscriptionError`: `TryGetErrorListResponseModel` 422 (`ErrorListResponseModel`), `TryGetRawError` fallback. | None · `sdk/dotnet/map/operations/Subscriptions.md`; `Models/CreateSubscription.cs` |
| Subscriptions · `FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Reference: string?` | `SubscriptionResponse.Subscription` optional; Case A `FindSubscriptionError`: `TryGetNoContent` 404, `TryGetRawError` fallback. | None · `sdk/dotnet/map/operations/Subscriptions.md` |

`Subscription` reads optional `id`, `state`, `product`, `customer`, `product_price_in_cents`, `current_billing_amount_in_cents`, `current_period_ends_at`, `currency`, `reference`, `payment_collection_method` (`sdk/dotnet/src/MaxioAdvancedBilling/Models/Subscription.cs`). `IntervalUnit` values are `day`, `month`; `SubscriptionState` is an open string enum. `CollectionMethod` values are `automatic`, `remittance`, `prepaid`, `invoice`; remittance is selected for invoicing without a payment profile (`Models/Enums/IntervalUnit.cs`, `Models/Enums/SubscriptionState.cs`, `Models/Enums/CollectionMethod.cs`).

Client: `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBillingClientOptions)`; BasicAuth is API key username and literal protocol password `x`. Production server group has US and EU; Ebb has US and EU; this scope uses Production US. Override `Server.Production.Us.BaseUrl` or set `Server.Production.Us.Site`. No dedicated sandbox enum exists; use sandbox credentials/site. Sources: `sdk/dotnet/sdk-map.md`, `dotnet-authentication`.

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Selected handle belongs to the offered, unarchived family products | `CreateSubscription` ← `ListProductsForProductFamily` | Before claim and write in subscription service |
| Customer ID belongs to resolved caller's customer | `CreateSubscription` ← `ReadCustomerByReference` / `CreateCustomer` | Before subscription write in subscription service |

## 3. Trap notes

- Setup: client lifetime, timeout and server override can silently change destination or budget — MUST load maxio-advanced-billing:dotnet-client-initialization and maxio-advanced-billing:dotnet-configuration-resilience.
- Authentication: both Basic credential parts and startup validation matter — MUST load maxio-advanced-billing:dotnet-authentication.
- Calls and models: request envelopes, open enums and response envelopes can be mistaken — MUST load maxio-advanced-billing:dotnet-calling-endpoints and maxio-advanced-billing:dotnet-models.
- Errors: a deserialization failure is distinct from a typed API error — MUST load maxio-advanced-billing:dotnet-error-handling.
- Tests: transport failures need a real SDK transport seam — MUST load maxio-advanced-billing:dotnet-testing.

## 4. REQUIRED READING

- maxio-advanced-billing:dotnet-client-initialization · setup
- maxio-advanced-billing:dotnet-authentication · setup
- maxio-advanced-billing:dotnet-configuration-resilience · setup, reads and writes
- maxio-advanced-billing:dotnet-calling-endpoints · SDK calls
- maxio-advanced-billing:dotnet-models · SDK models
- maxio-advanced-billing:dotnet-error-handling · error boundary
- maxio-advanced-billing:dotnet-testing · transport tests

A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| Concern | Decision |
| --- | --- |
| Credential fail-fast | Bind `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, `Maxio:BaseUrl`; require nonblank key, family, and subdomain unless base URL is supplied before startup. |
| Secret sourcing & rotation | User secrets/environment into configuration; singleton snapshots settings on creation, restart to rotate. |
| Total timeout budget | 5 seconds per attempt; 1 read retry, caller cancellation bounds whole operation at 15 seconds. |
| Retries | One retry on reads; `MaxRetries = 0` per write. |
| Idempotency & ambiguous writes | Both writes have no caller-supplied request key; stable app references plus durable claims and reconciliation. |
| Observability | Log outcomes and provider status at warning/error; do not log credentials, customer details or provider bodies. No correlation ID is declared on these error shapes. |
| Sensitive data | Customer email and name; request body logging off, explicit logger factory; no form request used. |
| Environment selection | Production US is the only group used. US/EU also exist for Ebb; sandbox uses configured sandbox site, no sandbox enum. `BaseUrl` takes precedence. |
| Duplicate prevention | Primary-key claim per customer and per user/product in catalog database before writes; claims remain when outcome uncertain. |
| Partial results | Product list advertises truncation; writes reject a truncated catalog. |
| Unknown outcomes | Re-read by stable customer/subscription reference; persist unknown claim when not found. |
| Missing local records | Always re-read customer by reference before reporting no subscriptions. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| CreateCustomer | Catalog database claim row | Primary key | `TryClaim` duplicate catch | `TryClaim`, `EnsureCustomer` calling `Customers.CreateCustomer` |
| CreateSubscription | Catalog database claim row | Primary key | `TryClaim` duplicate catch | `TryClaim`, `Subscribe` calling `Subscriptions.CreateSubscription` |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| ListProductsForProductFamily | 100 pages of 200 | `truncated` response field; reject writes on truncation | `GetPlans` |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| CreateCustomer | ReadCustomerByReference | deterministic user reference | `EnsureCustomer` catch and `FindCustomer` on subsequent requests | `BillingRecoveryTests.LostResponsesAreReconciledWithoutRepeatingWrites`, `UnresolvedCustomerClaimBlocksResendUntilProviderRecordAppears` |
| CreateSubscription | FindSubscription | deterministic user and plan reference | `Subscribe` catch and `FindSubscription` on subsequent requests | `BillingRecoveryTests.LostResponsesAreReconciledWithoutRepeatingWrites`, `UnresolvedSubscriptionClaimBlocksResendUntilProviderRecordAppears` |

## 6. Assumptions & Blockers

- The current site uses products that permit signup without payment; other catalogs requiring a payment method will be rejected until payment collection is implemented.
- EF SQL Server is the existing durable store; in-memory mode intentionally loses claims on restart, as specified by the task.
- Customer and subscription references identify this app's user and user/product respectively; a second enrollment in the same product returns the existing subscription rather than creating another.
- Subscription 422 responses are retained as uncertain because the SDK's operation documentation says a 3-D Secure flow can also return 422. Resolution looks up the reference on later requests; an operator must investigate a claim if it remains unresolved.

## 7. Source labels

SDK contracts above cite paths relative to the plugin root. Application persistence, cap and failure policy are implementation decisions. Provider behavior after ambiguous writes and sandbox product settings are verified by live traffic.
