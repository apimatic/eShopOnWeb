# Maxio Advanced Billing integration plan

## 1. Scope and sequence

1. Configure the SDK, credentials and sandbox site. List the configured family's products with `ListProductsForProductFamily`.
2. Resolve the authenticated Identity user; find a customer by reference or claim and `CreateCustomer`.
3. Validate the selected product against the family list; claim and `CreateSubscription`, reconcile with `FindSubscription`.
4. Read the customer by reference and list that customer's subscriptions using `ListSubscriptions`.

## 2. CONTRACT SHEET

Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter, built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is fully qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

| Controller and signature | Request and relevant body | Response / error / paging | Source |
| --- | --- | --- | --- |
| ProductFamilies.ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | ProductFamilyId: string required, Page: int, PerPage: int; no body | IReadOnlyList<ProductResponse> → product: Product (required); A: ListProductsForProductFamilyError.TryGetString (404), TryGetRawError; page/per-page | map/operations/ProductFamilies.md; Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs; Models/ProductResponse.cs; Models/Product.cs |
| Customers.ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Reference: string required; no body | CustomerResponse → customer: Customer (required), id: int?; B: RawError | map/operations/Customers.md; Requests/Customers/ReadCustomerByReferenceRequest.cs; Models/CustomerResponse.cs; Models/Customer.cs |
| Customers.CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Body: CreateCustomerRequest? → customer: CreateCustomer required → first_name, last_name, email: string required, reference: string? | CustomerResponse → customer.id; A: CreateCustomerError.TryGetCustomerErrorResponseModel (422), TryGetRawError; no caller key | map/operations/Customers.md; Requests/Customers/CreateCustomerOperationRequest.cs; Models/CreateCustomerRequest.cs; Models/CreateCustomer.cs |
| Subscriptions.CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Body: CreateSubscriptionRequest? → subscription: CreateSubscription required → product_handle: string?, customer_id: int?, reference: string?; product and customer are required by semantics; omitted payment information is allowed for the seeded products | SubscriptionResponse → subscription: Subscription?, id, state, product_price_in_cents, current_period_ends_at, product, currency; A: CreateSubscriptionError.TryGetErrorListResponseModel (422), TryGetRawError; no caller key | map/operations/Subscriptions.md; Requests/Subscriptions/CreateSubscriptionOperationRequest.cs; Models/CreateSubscriptionRequest.cs; Models/CreateSubscription.cs; Models/SubscriptionResponse.cs; Models/Subscription.cs |
| Subscriptions.FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | Reference: string?; no body | SubscriptionResponse; A: FindSubscriptionError.TryGetNoContent (404), TryGetRawError | map/operations/Subscriptions.md; Requests/Subscriptions/FindSubscriptionRequest.cs |
| Subscriptions.ListSubscriptions(ListSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | CustomerId: int?, Page: int, PerPage: int; no body | IReadOnlyList<SubscriptionResponse>; B: RawError; page/per-page | map/operations/Subscriptions.md; Requests/Subscriptions/ListSubscriptionsRequest.cs |
| Sites.ReadSite(RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) | no request or body | SiteResponse → site: Site required → currency: string?; B: RawError | map/operations/Sites.md; Models/SiteResponse.cs; Models/Site.cs |

Product fields used: id, name, handle, price_in_cents, interval, interval_unit, archived_at, all optional. Product family handle is passed as `handle:<handle>`; request docs specify a maximum page size of 200. State and interval-unit are open-string enums; preserve their wire values. `Site.RelationshipInvoicingEnabled` (wire `relationship_invoicing_enabled`, optional) selects `CreateSubscription.PaymentCollectionMethod` (wire `payment_collection_method`): `CollectionMethod.Remittance` (`remittance`) for relationship invoicing and `CollectionMethod.Invoice` (`invoice`) for legacy statements. A missing architecture fails closed. Source: Models/Site.cs; Models/CreateSubscription.cs; Models/Enums/CollectionMethod.cs. Live sandbox confirmed that the default automatic collection rejects creation without a payment method.

Authentication: BasicAuth.Username is the API key, Password is `x`. Server groups are Production (US `https://{site}.chargify.com`, EU `https://{site}.ebilling.maxio.com`) and Ebb (`https://events.chargify.com/{site}` for both). These calls use Production. Use US site selection; BaseUrl overrides Production.US.BaseUrl. Source: sdk-map.md.

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Requested product handle must belong to the configured family and be available | CreateSubscription ← ListProductsForProductFamily | Before claiming or creating a subscription |
| Customer ID must identify the authenticated user's customer | CreateSubscription ← ReadCustomerByReference / CreateCustomer | Before subscription creation |

## 3. Trap notes

- Client setup: endpoint selection, credential capture, and logging have non-obvious lifetime and secret exposure implications. **MUST load maxio-advanced-billing:dotnet-client-initialization** and **MUST load maxio-advanced-billing:dotnet-authentication**.
- Calls and models: envelopes, optional fields, open enums and operation signatures need exact handling. **MUST load maxio-advanced-billing:dotnet-calling-endpoints** and **MUST load maxio-advanced-billing:dotnet-models**.
- Reads and writes: retry, pagination, timeouts, and uncertain write outcomes have different failure modes. **MUST load maxio-advanced-billing:dotnet-configuration-resilience**.
- Error boundary: status errors and malformed payloads have distinct exception types. **MUST load maxio-advanced-billing:dotnet-error-handling**.
- Tests: transport failures need to exercise the SDK HTTP seam. **MUST load maxio-advanced-billing:dotnet-testing**.

## 4. REQUIRED READING

- maxio-advanced-billing:dotnet-client-initialization — client setup
- maxio-advanced-billing:dotnet-authentication — credentials
- maxio-advanced-billing:dotnet-calling-endpoints — calls
- maxio-advanced-billing:dotnet-models — models
- maxio-advanced-billing:dotnet-error-handling — error boundary
- maxio-advanced-billing:dotnet-configuration-resilience — timeout, retries, pagination and reconciliation
- maxio-advanced-billing:dotnet-testing — transport tests

A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| Concern | Decision |
| --- | --- |
| Credential fail-fast | Validate Maxio:ApiKey, Maxio:Subdomain and Maxio:ProductFamilyHandle before serving; BaseUrl may substitute for subdomain. |
| Secret sourcing & rotation | User secrets in development or configuration provider; singleton captures credentials at first resolution, restart after rotation. |
| Total timeout | 5-second attempts, one read retry, a shared 15-second request budget; a write reconciliation may add up to 15 seconds. |
| Retry decision | One retry for reads; per-call MaxRetries=0 for writes. |
| Idempotency and ambiguous writes | Neither create operation exposes a caller key; durable claims and reference lookup reconcile. The generated Idempotency-Key is not relied on. |
| Observability | Log operation and status without credentials, request bodies or personal data. The error body used here exposes no documented correlation field. |
| Sensitive data | Customer creation sends personal data; explicitly provide LoggerFactory and disable body logging. |
| Environment selection | US sandbox site from configuration; optional BaseUrl overrides verbatim. No sandbox enum exists. Ebb is unused. Production deployments configure their own site. |
| Duplicate prevention | Unique primary-key claims in application-owned CatalogContext, acquired before SDK writes; pending claims never blindly repeat an ambiguous write. |
| Partial results | Responses expose truncation when page cap is reached. |
| Unknown outcomes | Save pending before write, immediately reconcile by reference on failure; later attempts also reconcile, never blindly resend. |
| Missing local records | Read the customer by reference before reporting no subscriptions. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| CreateCustomer | CatalogContext claim primary key per user | Primary-key collision | DbUpdateException or in-memory duplicate exception | SubscriptionService.TryClaim → SubscriptionService.EnsureCustomer (CreateCustomer) |
| CreateSubscription | CatalogContext claim primary key per user and product | Primary-key collision | DbUpdateException or in-memory duplicate exception | SubscriptionService.TryClaim → SubscriptionService.Subscribe (CreateSubscription) |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| ListProductsForProductFamily | 10 pages of 200 | truncated field | SubscriptionService.Products |
| ListSubscriptions | 10 pages of 200 | truncated field | SubscriptionService.Mine |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| CreateCustomer | ReadCustomerByReference | deterministic user reference | SubscriptionService.EnsureCustomer catch and subsequent EnsureCustomer lookup | SubscriptionRecoveryTests.LostResponsesAreReconciledWithoutRepeatingEitherWrite; UnresolvedCustomerWriteRemainsClaimedAndIsNotRepeated |
| CreateSubscription | FindSubscription | deterministic user/product reference | SubscriptionService.Subscribe catch and subsequent Subscribe lookup | SubscriptionRecoveryTests.LostResponsesAreReconciledWithoutRepeatingEitherWrite; UnresolvedSubscriptionWriteRemainsClaimedAndIsNotRepeated |

## 6. Assumptions & Blockers

The product family is the offering boundary. A shopper may have at most one integration-created subscription per product; repeat requests return the existing subscription. In-memory storage is intentionally limited to one process and loses claims at restart, as specified by the task. SQL Server deployments need the claim migration applied.

## 7. Source labels

SDK paths above are relative to the plugin's `sdk/dotnet/`; application decisions are as stated in section 5. Provider response timing for reference lookup after an ambiguous write is UNVERIFIED; unresolved claims stay pending rather than being retried.
