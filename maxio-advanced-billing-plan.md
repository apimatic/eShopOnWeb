# Maxio Advanced Billing plan

## 1. Scope & sequence

1. Resolve the configured product-family handle to the offered catalog with `ProductFamilies.ListProductsForProductFamily`; enumerate the pages with a hard cap and return the partial flag if capped.
2. Ensure the Maxio customer by the eShop user reference: `Customers.ReadCustomerByReference`, then claim a local create slot and call `Customers.CreateCustomer` only when absent. Persist the customer id/result.
3. Validate the requested plan handle against step 1 before creating a subscription. Claim one subscription per eShop user and product handle; create with `Subscriptions.CreateSubscription`, storing a stable subscription reference and response.
4. Reconcile ambiguous create outcomes by reference using `Customers.ReadCustomerByReference` or `Subscriptions.FindSubscription`.
5. For the account view, resolve the user by Maxio customer reference, then use `Customers.ListCustomerSubscriptions`; return plan, price, state, and the billing date from the provider response.

## 2. CONTRACT SHEET

⚠ Signatures are generated code, verbatim — each operation with input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.

⚠ Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

| Controller property | Method signature | Request record + members | Body model + fields read or sent | Response envelope + fields read | Error case | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `MaxioAdvancedBilling.Api.ProductFamilies` | `Task<IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>> ListProductsForProductFamily(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: `ProductFamilyId: string` required; `Page: int`, `PerPage: int`, `IncludeArchived: bool?` optional. Request docs allow a family ID or `handle:`-prefixed handle; use configured family handle, page 1+, per page ≤200, omit archived. | `MaxioAdvancedBilling.Models.ProductResponse` has required `Product (product): MaxioAdvancedBilling.Models.Product`; read `Id (id): int?`, `Handle (handle): string?`, `Name (name): string?`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): MaxioAdvancedBilling.Models.Enums.IntervalUnit?`, `ArchivedAt (archived_at): DateTimeOffset?`. | `IReadOnlyList<ProductResponse>`; each list item wraps one `product`. | Case A: `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`; `TryGetString(out string?)` for 404, else `TryGetRawError(out RawError?)`. | Page-number query, no SDK pager. | `map/operations/ProductFamilies.md`; named request/model files; `Api/ProductFamilies.cs` |
| `MaxioAdvancedBilling.Api.Customers` | `Task<MaxioAdvancedBilling.Models.CustomerResponse> ReadCustomerByReference(MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`: `Reference: string` required. | `MaxioAdvancedBilling.Models.CustomerResponse` wraps customer; use `Customer.Id (id): int?` and `Customer.Reference (reference): string?`. | `CustomerResponse` → customer envelope. | Case B: `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; `StatusCode`, `ReadAsString()`/other RawError accessors. | None. | `map/operations/Customers.md`; named request/model files; `Api/Customers.cs` |
| `MaxioAdvancedBilling.Api.Customers` | `Task<MaxioAdvancedBilling.Models.CustomerResponse> CreateCustomer(MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest`: optional `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?`; app supplies it. | `CreateCustomerRequest.Customer (customer): MaxioAdvancedBilling.Models.CreateCustomer` required; `CreateCustomer.FirstName (first_name): string`, `LastName (last_name): string`, `Email (email): string` required; `Reference (reference): string?` optional and set to stable eShop user reference. | `CustomerResponse` → customer `Id` and `Reference`. | Case A: `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`; `TryGetCustomerErrorResponseModel(out CustomerErrorResponseModel?)` for 422, else `TryGetRawError(out RawError?)`. | None. | `map/operations/Customers.md`; named request/model files; `Api/Customers.cs` |
| `MaxioAdvancedBilling.Api.Subscriptions` | `Task<MaxioAdvancedBilling.Models.SubscriptionResponse> CreateSubscription(MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest`: optional `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?`; app supplies it. | `CreateSubscriptionRequest.Subscription (subscription): MaxioAdvancedBilling.Models.CreateSubscription` required. Send `ProductHandle (product_handle): string?`, `CustomerId (customer_id): int?`, stable `Reference (reference): string?`, and `PaymentCollectionMethod (payment_collection_method): CollectionMethod.Invoice`; this avoids immediate card collection for the sandbox signup flow. The request docs require a product handle or id and customer id, reference, or attributes. Do not send payment details or override the seeded price point. | `SubscriptionResponse` → optional `Subscription (subscription)`; read `Id (id): int?`, `State (state): MaxioAdvancedBilling.Models.Enums.SubscriptionState?`, `ProductPriceInCents (product_price_in_cents): long?`, `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?`, `NextAssessmentAt (next_assessment_at): DateTimeOffset?`, `Product (product): MaxioAdvancedBilling.Models.Product?`, whose `Name` and `Handle` are optional. | Case A: `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`; `TryGetErrorListResponseModel(out ErrorListResponseModel?)` for 422, else `TryGetRawError(out RawError?)`. | None. | `map/operations/Subscriptions.md`; named request/model files; `Api/Subscriptions.cs` |
| `MaxioAdvancedBilling.Api.Subscriptions` | `Task<MaxioAdvancedBilling.Models.SubscriptionResponse> FindSubscription(MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest`: optional `Reference: string?`; set the stored create reference. | `SubscriptionResponse` envelope and inner fields as above. | `SubscriptionResponse` → optional `Subscription`, including `Id`, `Reference`, `State`, price, and billing dates. | Case A: `ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`; `TryGetNoContent(out RawError?)` for 404, else `TryGetRawError(out RawError?)`. | None. | `map/operations/Subscriptions.md`; named request/model files; `Api/Subscriptions.cs` |
| `MaxioAdvancedBilling.Api.Customers` | `Task<IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>> ListCustomerSubscriptions(MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest`: `CustomerId: int` required. | `SubscriptionResponse` envelope and inner fields as above. | `IReadOnlyList<SubscriptionResponse>`; each row wraps one subscription. | Case B: `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`. | None (plain response list). | `map/operations/Customers.md`; named request/model files; `Api/Customers.cs` |

⚠ **Response handling:** the generated operation catch must handle typed `ApiException<TError>` plus `MaxioAdvancedBilling.Core.Exceptions.ResponseDeserializationException` (or base `ApiException`). A 2xx body missing a required member or non-2xx body not matching its generated error type raises `ResponseDeserializationException`, which retains HTTP status and target type but is not `ApiException<TError>`.

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Requested product handle must be one of the products offered for the configured family. | `CreateSubscription` ← `ListProductsForProductFamily` | Before `CreateSubscription`, compare the request handle with the current listed `Product.Handle` values; reject anything absent or archived. |

### Enum value tables

None required to construct requests. `Subscription.State` and product interval enums are read from provider responses and surfaced as their wire values; the app does not choose enum constants.

### Client construction, authentication, servers

- Construct one singleton `MaxioAdvancedBillingClient` through `AddMaxioAdvancedBillingClient`; its options/client are captured when first resolved.
- Bind `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, and optional `Maxio:BaseUrl` from `IConfiguration`. Fail host startup when required values are missing or whitespace.
- Maxio SDK Basic auth: `BasicAuth.Username = Maxio:ApiKey`, `BasicAuth.Password = "x"` (SDK-defined); configure only the required BasicAuth scheme.
- All operations in scope use server group `Production`; use `ServerEnvironment.Us`, set the site to `Maxio:Subdomain`, or set `Server.Production.Us.BaseUrl` to `Maxio:BaseUrl` verbatim when supplied. The map declares no Sandbox environment. For sandbox runs use the provided sandbox site subdomain/key, and use the BaseUrl override when the sandbox host differs from the mapped US site template.

## 3. Trap notes

- Client registration captures credentials and options in a singleton; a rotated key does not take effect until restart. **MUST load maxio-advanced-billing:dotnet-client-initialization**
- Basic auth is the API key as username and the literal SDK password. **MUST load maxio-advanced-billing:dotnet-authentication**
- Each operation accepts one generated request record and writes need an explicit no-retry policy. **MUST load maxio-advanced-billing:dotnet-calling-endpoints**
- Product and subscription responses are nested envelopes and enum values are open strings. **MUST load maxio-advanced-billing:dotnet-models**
- Typed provider errors do not cover malformed bodies or transport failures; an incomplete catch can leak customer/signup failures. **MUST load maxio-advanced-billing:dotnet-error-handling**
- The SDK timeout is per attempt and page walking has no SDK pager; an unbounded list can hang or silently truncate. **MUST load maxio-advanced-billing:dotnet-configuration-resilience**
- Test doubles must follow the generated client's SDK seams instead of inventing provider contracts. **MUST load maxio-advanced-billing:dotnet-testing**

## 4. REQUIRED READING

- `maxio-advanced-billing:dotnet-client-initialization` — client DI and options lifecycle
- `maxio-advanced-billing:dotnet-authentication` — Basic auth binding
- `maxio-advanced-billing:dotnet-calling-endpoints` — operation requests and writes
- `maxio-advanced-billing:dotnet-models` — envelopes and open enums
- `maxio-advanced-billing:dotnet-error-handling` — SDK exception handling
- `maxio-advanced-billing:dotnet-configuration-resilience` — timeouts, retries, paging, logging
- `maxio-advanced-billing:dotnet-testing` — any Maxio stubs or test setup

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Bind through `IConfiguration` from the `Maxio:` keys above; validate nonblank key, subdomain, and product-family handle during host startup before resolving the SDK client. |
| 2 | Secret sourcing & rotation | Development values come from .NET user-secrets; deployments inject configuration securely. The DI singleton captures options on first resolution; restart the host to rotate the key. |
| 3 | Total timeout budget | SDK `Timeout=8s` per attempt; use one linked 30s deadline for the whole endpoint flow (including reconciliation) and pass its token to every SDK call. |
| 4 | Retry decision, reads and writes | Keep one retry for GET reads. Pass `RequestOptions.MaxRetries=0` on customer and subscription POSTs; do not disable read retries client-wide. |
| 5 | Idempotency & ambiguous writes | Neither POST request has an SDK idempotency-key member; injected `Idempotency-Key` is not idempotent. Use customer `Reference` and subscription `Reference` as lookup keys, and persist app-owned claims first. Re-read by reference after ambiguous failures. |
| 6 | Observability | SDK request/response metadata at Information, provider failures at Warning/Error, body logging off. Generated typed bodies expose validation error fields but no declared correlation ID; log ASP.NET `TraceIdentifier` with status/operation and do not emit PII-bearing error text. |
| 7 | Sensitive data | Customer name/email are PII. Explicitly set `LogRequestBody=false` and assign the host `ILoggerFactory`; avoid logging request/error bodies. There is no form body in this scope, so no form-key deny-list additions. |
| 8 | Environment selection | Scope uses only `Production.Us` server group. SDK declares `Us` and `Eu`, not a Sandbox environment. Development/test use the supplied sandbox subdomain and API key; optional `Maxio:BaseUrl` overrides verbatim if necessary. |
| 9 | Duplicate prevention under concurrency | App-owned EF tables in the identity DB use primary keys for customer-reference and user+plan claims. Insert the claim before each POST; the store rejects the competing insert; catch the duplicate-key `DbUpdateException` and reconcile/return the earlier outcome. In-memory mode only persists the guarantee for that process as documented in the task; production SQL persistence spans restarts. |
| 10 | Partial results | Product list cap: at most 10 pages × 200 products. Return `isPartial=true` with the plans if the tenth page is full; otherwise false. |
| 11 | Unknown outcomes | On network timeout/connection loss for customer create, re-read by the exact customer reference; for subscription create, `FindSubscription` by exact subscription reference. If no provider record is found, retain a pending claim and surface an unknown/pending result; later retry reconciles before any POST. |
| 12 | Missing local records | The account read does not depend on a stored Maxio ID. Derive customer reference from the JWT identity and call `ReadCustomerByReference`; 404 means no Maxio customer/subscriptions yet, so return an empty list. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | EF identity DB `MaxioCustomerLinks`, primary key `CustomerReference` | Primary-key collision on claim insert before SDK call | `DbUpdateException` catch in `EnsureCustomerAsync`; resolve existing claim/reference | `MaxioSubscriptionService.EnsureCustomerAsync`: `_db.MaxioCustomerLinks.Add(claim)` + `SaveChangesAsync` → `_client.Customers.CreateCustomerAsResult(...)` |
| `CreateSubscription` | EF identity DB `MaxioSubscriptionClaims`, composite primary key `UserId` + `PlanHandle` | Primary-key collision on claim insert before SDK call | `DbUpdateException` catch in `SubscribeAsync`; reconcile by stored subscription reference | `MaxioSubscriptionService.SubscribeAsync`: `_db.MaxioSubscriptionClaims.Add(claim)` + `SaveChangesAsync` → `_client.Subscriptions.CreateSubscriptionAsResult(...)` |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` | `LoadPlansAsync`: at most 10 pages × 200 products | `SubscriptionPlansResponse.IsPartial` | `MaxioSubscriptionService.LoadPlansAsync`; returns `IsPartial=true` if page 10 is full |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference` | Stable hashed eShop user reference set in `CreateCustomer.Reference` | `EnsureCustomerAsync` performs an immediate lookup; `MaxioReconciliationWorker` calls `ReconcilePendingAsync` to sweep pending claims | `MaxioSubscriptionServiceTests.UnknownCustomerWriteIsReconciledAndNotSentAgain` |
| `CreateSubscription` | `FindSubscription` | Stable hashed subscription reference persisted in the local claim and sent as `CreateSubscription.Reference` | `SubscribeAsync` performs an immediate lookup; `MaxioReconciliationWorker` calls `ReconcilePendingAsync` to sweep pending claims | `MaxioSubscriptionServiceTests.UnknownSubscriptionWriteIsReconciledAndNotSentAgain` |

## 6. Assumptions & Blockers

- Assumption: a user can hold one subscription per plan handle. The user+plan claim makes repeat clicks idempotent and returns/reconciles the existing outcome.
- No Maxio operation is missing for listing offerings, customer provisioning, subscription creation, customer subscription listing, or reference reconciliation. The Maxio SDK does not declare a sandbox environment; sandbox traffic must use the sandbox site subdomain/key and, when needed, `Maxio:BaseUrl`.

## 7. Source labels

Each operation row cites its controller page and named request/model files. All operation methods use the API source named in the map header. SDK type namespaces come from the `sdk-map.md` namespace table and the named model/request/error source paths. No Maxio facts in this sheet are based on external sources.

