# Maxio Advanced Billing integration plan

## 1. Scope and sequence

1. Configure the SDK and durable claims. 2. Read the site's currency with `Sites.ReadSite` and list eligible products with `Products.ListProducts`. 3. Resolve or create a customer with `Customers.ReadCustomerByReference` and `Customers.CreateCustomer`. 4. Find or create a subscription with `Subscriptions.FindSubscription` and `Subscriptions.CreateSubscription`. 5. Read account subscriptions with `Customers.ListCustomerSubscriptions`.

## 2. CONTRACT SHEET

Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

| Operation | Request and body | Response, errors, paging | Source |
| --- | --- | --- | --- |
| `client.Sites.ReadSite(RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | No input record. | `MaxioAdvancedBilling.Models.SiteResponse.Site (site): Site` required; `Site.Currency (currency): string?` optional. Case B `RawError`; no paging. | `sdk/dotnet/map/operations/Sites.md`, `sdk/dotnet/src/MaxioAdvancedBilling/Models/SiteResponse.cs`, `Site.cs` |
| `client.Products.ListProducts(ListProductsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Products.ListProductsRequest`: `Page: int`, `PerPage: int`, `IncludeArchived: bool?` optional; page starts at 1, max per page 200. | `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>`; each `Product` required; `Product` has optional `Id (id): int?`, `Name (name): string?`, `Handle (handle): string?`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): IntervalUnit?`, `ProductFamily (product_family): ProductFamily?`, `ArchivedAt (archived_at): DateTimeOffset?`; family has `Handle (handle): string?`. Case B `RawError`; manual page/per-page. | `sdk/dotnet/map/operations/Products.md`, `sdk/dotnet/src/MaxioAdvancedBilling/Models/Product.cs`, `ProductFamily.cs` |
| `client.Customers.ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest.Reference: string`, required. | `MaxioAdvancedBilling.Models.CustomerResponse.Customer (customer): Customer`, required; `Customer.Id (id): int?`; Case B `RawError`; no paging. | `sdk/dotnet/map/operations/Customers.md`, `sdk/dotnet/src/MaxioAdvancedBilling/Models/Customer.cs` |
| `client.Customers.CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest.Body: CreateCustomerRequest?`; body `Customer (customer): CreateCustomer` required; `FirstName (first_name): string`, `LastName (last_name): string`, `Email (email): string` required, `Reference (reference): string?`; no idempotency member. | `CustomerResponse.Customer`; Case A `MaxioAdvancedBilling.Errors.CreateCustomerError`, `TryGetCustomerErrorResponseModel` (422), `TryGetRawError`; no paging. | `sdk/dotnet/map/operations/Customers.md`, `sdk/dotnet/src/MaxioAdvancedBilling/Models/CreateCustomer.cs` |
| `client.Subscriptions.FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest.Reference: string?`. | `MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription (subscription): Subscription?`; Case A `MaxioAdvancedBilling.Errors.FindSubscriptionError`, `TryGetNoContent` (404), `TryGetRawError`; no paging. | `sdk/dotnet/map/operations/Subscriptions.md` |
| `client.Subscriptions.CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest.Body: CreateSubscriptionRequest?`; body `Subscription (subscription): CreateSubscription` required; `ProductHandle (product_handle): string?`, `CustomerId (customer_id): int?`, `Reference (reference): string?`; product and customer are semantically required, alternate product/customer attributes omitted; no idempotency member. | `SubscriptionResponse.Subscription`; Case A `MaxioAdvancedBilling.Errors.CreateSubscriptionError`, `TryGetErrorListResponseModel` (422), `TryGetRawError`; no paging. | `sdk/dotnet/map/operations/Subscriptions.md`, `sdk/dotnet/src/MaxioAdvancedBilling/Models/CreateSubscription.cs` |
| `client.Customers.ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest.CustomerId: int` required. | `IReadOnlyList<SubscriptionResponse>`; `Subscription.Id (id): int?`, `State (state): SubscriptionState?`, `Product (product): Product?`, `ProductPriceInCents (product_price_in_cents): long?`, `Currency (currency): string?`, `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?`, `Reference (reference): string?`; all optional. Case B `RawError`; no pagination parameters. | `sdk/dotnet/map/operations/Customers.md`, `sdk/dotnet/src/MaxioAdvancedBilling/Models/Subscription.cs` |

Case B `MaxioAdvancedBilling.Core.ErrorResponse.RawError` has StatusCode, ReadAsBytes, ReadAsString, ReadAsJson. Enum `IntervalUnit` values are `day`, `month`; `SubscriptionState` is open and includes `active`, `pending`, `canceled` and other provider states. Client: `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBillingClientOptions)`, `BasicAuth` uses `MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials`. Production group US and EU templates and overrides are in `sdk/dotnet/sdk-map.md`; SDK has no distinct sandbox enum.

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Requested handle is in configured family's non-archived list | `CreateSubscription` ← `ListProducts` | subscription service before any write |
| Customer ID belongs to caller's customer reference | `CreateSubscription` ← `ReadCustomerByReference` / `CreateCustomer` | subscription service before creation |

## 3. Trap notes

- Client construction and auth have lifecycle and credential pitfalls. **MUST load maxio-advanced-billing:dotnet-client-initialization** and **maxio-advanced-billing:dotnet-authentication**.
- Requests, response envelopes, open enums and errors require careful handling. **MUST load maxio-advanced-billing:dotnet-calling-endpoints**, **maxio-advanced-billing:dotnet-models**, **maxio-advanced-billing:dotnet-error-handling**.
- Retries, time budgets, paging, logging and ambiguous writes can change results. **MUST load maxio-advanced-billing:dotnet-configuration-resilience**.
- Failure simulation needs the SDK HTTP seam. **MUST load maxio-advanced-billing:dotnet-testing**.

## 4. REQUIRED READING

`maxio-advanced-billing:dotnet-client-initialization` · client; `maxio-advanced-billing:dotnet-authentication` · credentials; `maxio-advanced-billing:dotnet-calling-endpoints` · calls; `maxio-advanced-billing:dotnet-models` · models; `maxio-advanced-billing:dotnet-error-handling` · errors; `maxio-advanced-billing:dotnet-configuration-resilience` · timeouts, retries, logging, pagination; `maxio-advanced-billing:dotnet-testing` · tests.

A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| Concern | Decision |
| --- | --- |
| Credential fail-fast | Bind `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, optional `Maxio:BaseUrl`; reject missing required settings at startup. |
| Secret sourcing & rotation | User secrets/environment configuration; singleton client captures settings on first resolution; rotation requires restart. |
| Total timeout | `SubscriptionEndpoints.Execute` applies a 35-second request budget; uncertain writes may spend up to 18 additional seconds on recovery after cancellation. Each SDK attempt is limited to 8 seconds. |
| Retry decision | Reads have one retry; all creates use `MaxRetries = 0`. |
| Idempotency | Neither create request has a real idempotency key. Persist claims before writes and reconcile via supplied references. |
| Observability | Log sanitized errors and HTTP status; no bodies or credentials. Provider correlation ID is not documented in these error model sources. |
| Sensitive data | Customer request includes personal information. Disable body and header logging and explicitly set logger factory. |
| Environments | Production group US `https://{site}.chargify.com`, EU `https://{site}.ebilling.maxio.com`; Ebb group US/EU `https://events.chargify.com/{site}` is unused. No sandbox enum: sandbox site credentials and configured sandbox subdomain isolate testing. BaseUrl overrides Production US verbatim. |
| Duplicate prevention | Persist primary-key claims in the existing catalog database before writes; in-memory mode intentionally lasts only for the run. |
| Partial results | Product page cap is explicit in response. |
| Unknown outcomes | Keep claims after uncertain writes and look up their references in the write catch and subsequent requests. Never issue another create while unresolved. |
| Missing records | Query customer by reference and subscriptions at provider even if local mapping is missing. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| CreateCustomer | Catalog database | claim primary key | `SubscriptionService.Claim` duplicate catch | `SubscriptionService.Claim` → `SubscriptionService.EnsureCustomer` |
| CreateSubscription | Catalog database | claim primary key | `SubscriptionService.Claim` duplicate catch | `SubscriptionService.Claim` → `SubscriptionService.Subscribe` |

### PAGED READS

| Read | What caps it | How caller learns answer was cut short | Where in the code |
| --- | --- | --- | --- |
| ListProducts | page and request deadline | response `truncated` | `SubscriptionService.Plans` |

### UNKNOWN OUTCOMES

| Write | Operation to re-read | Reference | Where in code | Connection-failure test |
| --- | --- | --- | --- | --- |
| CreateCustomer | ReadCustomerByReference | stable application user reference | `SubscriptionService.EnsureCustomer` catch and subsequent lookups | `SubscriptionRecoveryTests.LostResponsesAreReconciledWithoutRepeatingWrites`, `UnresolvedCustomerWriteIsNotRepeated` |
| CreateSubscription | FindSubscription | stable application user and plan reference | `SubscriptionService.Subscribe` catch and subsequent lookups | `SubscriptionRecoveryTests.LostResponsesAreReconciledWithoutRepeatingWrites`, `UnresolvedWriteKeepsItsClaimAndIsNotRepeated` |

## 6. Assumptions & Blockers

One enrollment per user and product handle is treated as the idempotency boundary; another plan is a distinct enrollment. The sandbox rejected automatic collection without a payment method; `Subscribe` selects `CollectionMethod.Remittance` for invoice collection without a card. The installed SDK is referenced in place and must be present on build machines. SQL deployment must apply the claim migration; in-memory data is ephemeral. User identity IDs must remain stable in a durable identity database.
