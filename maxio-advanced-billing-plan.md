# Maxio Advanced Billing integration plan

## Scope & sequence

| Step | Work | Maxio operations |
| --- | --- | --- |
| 1 | Bind and validate `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, optional `Maxio:BaseUrl`; register the SDK client and EF-backed claim records. | none |
| 2 | Offer only active products in the configured family; page through the full family result and validate a posted plan handle against that set before enrollment. | `ProductFamilies.ListProductsForProductFamily` |
| 3 | Claim the signed-in user’s Maxio customer mapping, look up by stable eShop user reference, and create only when the lookup reports no match. | `Customers.ReadCustomerByReference`, `Customers.CreateCustomer` |
| 4 | Claim the user/plan enrollment, reconcile by deterministic subscription reference, then create once and store the returned subscription ID and details. | `Subscriptions.FindSubscription`, `Subscriptions.CreateSubscription` |
| 5 | Use the claim’s customer ID to retrieve provider subscriptions and return the current product, recurring price, state, and next assessment date. | `Customers.ListCustomerSubscriptions` |

## CONTRACT SHEET

⚠ Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.

⚠ Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

All listed operations use `options.BasicAuth`, server group `Production`, and the throwing method plus its `…AsResult` sibling. Each call also accepts optional `MaxioAdvancedBilling.Core.RequestOptions` and a final `CancellationToken`. Product/customer/subscription records below are in `MaxioAdvancedBilling.Models`; request records are in `MaxioAdvancedBilling.Requests.<Controller>`; typed errors are in `MaxioAdvancedBilling.Errors`.

| Controller property · operation/signature | Request record + members | Body model + used fields | Response envelope + fields read | Error · pagination | Source |
| --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies.ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: `ProductFamilyId: string` required (family numeric ID or handle prefixed `handle:`); `Page: int` optional, default 1; `PerPage: int` optional, default 20, max 200; `IncludeArchived: bool?` optional (leave false); other optional date/filter/include members omitted. | none | `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>`; each `.Product` is required and exposes `Id: int?`, `Handle: string?`, `Name: string?`, `PriceInCents: long?`, `Interval: int?`, `IntervalUnit`, `ArchivedAt`; display only valid handles/IDs. | Case A `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`; `TryGetString(out string?)` [404], `TryGetRawError(out RawError?)` fallback. Manual page-number pagination; no SDK paging helper. | `map/operations/ProductFamilies.md`; `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `Models/ProductResponse.cs`, `Models/Product.cs`; `Models/Enums/IntervalUnit.cs`; `Api/ProductFamilies.cs` |
| `client.Customers.ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`: `Reference: string` required. | none | `MaxioAdvancedBilling.Models.CustomerResponse.Customer` required; read `Id: int?`, `Reference: string?`, and `Email: string?`. | Case B `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; `StatusCode`, `ReadAsBytes()`, `ReadAsString()`, `ReadAsJson<T>()`. No pagination. | `map/operations/Customers.md`; `Requests/Customers/ReadCustomerByReferenceRequest.cs`; `Models/CustomerResponse.cs`, `Models/Customer.cs`; `Api/Customers.cs` |
| `client.Customers.CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest`: `Body: CreateCustomerRequest?` optional. | `MaxioAdvancedBilling.Models.CreateCustomerRequest.Customer: CreateCustomer` required (`customer`); `MaxioAdvancedBilling.Models.CreateCustomer`: `FirstName: string` required (`first_name`), `LastName: string` required (`last_name`), `Email: string` required (`email`), `Reference: string?` optional (`reference`). Omit address/payment fields. | `MaxioAdvancedBilling.Models.CustomerResponse.Customer` required; read `Id`, `Reference`, `Email`. | Case A `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`; `TryGetCustomerErrorResponseModel(out CustomerErrorResponseModel?)` [422], raw fallback. No pagination. | `map/operations/Customers.md`; `Requests/Customers/CreateCustomerOperationRequest.cs`; `Models/CreateCustomerRequest.cs`, `Models/CreateCustomer.cs`, `Models/CustomerResponse.cs`, `Models/Customer.cs`; `Errors/CreateCustomerError.cs`; `Models/CustomerErrorResponseModel.cs`; `Api/Customers.cs` |
| `client.Subscriptions.FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest`: `Reference: string?` optional by generated nullability; supply the stored stable reference. | none | `MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription?`; read `Id`, `Reference`, and `State`. | Case A `ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`; `TryGetNoContent(out RawError?)` [404], raw fallback. No pagination. | `map/operations/Subscriptions.md`; `Requests/Subscriptions/FindSubscriptionRequest.cs`; `Models/SubscriptionResponse.cs`, `Models/Subscription.cs`; `Errors/FindSubscriptionError.cs`; `Api/Subscriptions.cs` |
| `client.Subscriptions.CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest`: `Body: CreateSubscriptionRequest?` optional. | `MaxioAdvancedBilling.Models.CreateSubscriptionRequest.Subscription: CreateSubscription` required (`subscription`); use `ProductId: int?` (`product_id`), `CustomerId: int?` (`customer_id`), `Reference: string?` (`reference`), and `PaymentCollectionMethod = CollectionMethod.Remittance`; leave trial and other optional members unset. Remittance avoids automatic card collection for payment-method-free enrollment. | `MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription?`; read `Id`, `State`, `ProductPriceInCents`, `NextAssessmentAt`, `CurrentPeriodEndsAt`, and nested `Product.Handle/Name`. Price is in cents; next assessment and period end are distinct dates. | Case A `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`; `TryGetErrorListResponseModel(out ErrorListResponseModel?)` [422], raw fallback. No pagination. | `map/operations/Subscriptions.md`; `Requests/Subscriptions/CreateSubscriptionOperationRequest.cs`; `Models/CreateSubscriptionRequest.cs`, `Models/CreateSubscription.cs`, `Models/Enums/CollectionMethod.cs`, `Models/SubscriptionResponse.cs`, `Models/Subscription.cs`, `Models/Product.cs`, `Models/Enums/SubscriptionState.cs`; `Errors/CreateSubscriptionError.cs`; `Models/ErrorListResponseModel.cs`; `Api/Subscriptions.cs` |
| `client.Customers.ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest`: `CustomerId: int` required. | none | `IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>`; unwrap each optional `.Subscription`; read `Id`, `State`, `ProductPriceInCents`, `NextAssessmentAt`, and nested `Product.Handle/Name`. | Case B `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; raw accessors above. No pagination. | `map/operations/Customers.md`; `Requests/Customers/ListCustomerSubscriptionsRequest.cs`; `Models/SubscriptionResponse.cs`, `Models/Subscription.cs`, `Models/Product.cs`; `Api/Customers.cs` |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| A submitted plan handle must be in the configured family’s current, non-archived product set. | `CreateSubscription` ← `ListProductsForProductFamily` | Before any customer/subscription write: resolve the configured family by `ProductFamilyId = "handle:" + Maxio:ProductFamilyHandle`, enumerate products, and require exact handle membership and a usable returned product ID. |

### Enums used

| Type | Values / use | Source |
| --- | --- | --- |
| `MaxioAdvancedBilling.Models.Enums.SubscriptionState` | Keep as provider state; no enum constant is sent in these calls. | `src/MaxioAdvancedBilling/Models/Enums/SubscriptionState.cs` |
| `MaxioAdvancedBilling.Models.Enums.IntervalUnit` | Keep as provider cadence; no enum constant is sent in these calls. | `src/MaxioAdvancedBilling/Models/Enums/IntervalUnit.cs` |

### Client, authentication, and server

| Concern | Fact | Source |
| --- | --- | --- |
| Client/DI | Use `AddMaxioAdvancedBillingClient`; the only constructor is `(HttpClient, MaxioAdvancedBillingClientOptions)`. | `sdk-map.md` · Getting a client |
| Credentials | Basic auth `Username` is the Chargify API key; `Password` is `x`. Configure `MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials`. | `sdk-map.md` · Servers & auth |
| Server selection | `MaxioAdvancedBilling.Servers.ServerEnvironment` has `Us` and `Eu`, not a sandbox enum. All scoped calls use `Production`; US template is `https://{site}.chargify.com`, EU is `https://{site}.ebilling.maxio.com`; `Production.<region>.Site` accepts the subdomain and `.BaseUrl` replaces the template. `Ebb` is not used. | `sdk-map.md` · Servers & auth |

### Trap notes

- Client options capture `Environment` and credentials at construction, while server options remain live; changing a setting has different effects depending on which one it is. **MUST load `maxio-advanced-billing:dotnet-client-initialization`**
- The credential option is Basic auth with two parts; an unset member can fail at the first call, and a blank configured member is not the same as a missing one. **MUST load `maxio-advanced-billing:dotnet-authentication`**
- Request records are generated independently from nested JSON body models, with optional request members that are not automatically validated. **MUST load `maxio-advanced-billing:dotnet-calling-endpoints`**
- Subscription state is an open enum; recurring dates and cents are nullable and come from nested response envelopes. **MUST load `maxio-advanced-billing:dotnet-models`**
- Error cases differ per operation, and a write can fail after the provider has acted. **MUST load `maxio-advanced-billing:dotnet-error-handling`**
- SDK timeout is not a whole-flow budget; POST retry behavior, manual pagination caps, base URL selection, and body logging all affect this request path. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`**
- The customer email and name are personal data in a JSON write body. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`**
- Any stubs or SDK-facing tests must match generated operation response envelopes and failures. **MUST load `maxio-advanced-billing:dotnet-testing`**

### REQUIRED READING

- `maxio-advanced-billing:dotnet-client-initialization` · configure/register the shared client.
- `maxio-advanced-billing:dotnet-authentication` · bind and validate Basic credentials.
- `maxio-advanced-billing:dotnet-calling-endpoints` · call operations and build request records/bodies.
- `maxio-advanced-billing:dotnet-models` · read open enums, nested models, dates, and cents.
- `maxio-advanced-billing:dotnet-error-handling` · handle typed/raw errors and unknown writes.
- `maxio-advanced-billing:dotnet-configuration-resilience` · timeouts, retries, pagination, base URL, and logging.
- `maxio-advanced-billing:dotnet-testing` · SDK stubs and tests.
- A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## PRODUCTION READINESS

| # | Concern | Decision | Source |
| --- | --- | --- | --- |
| 1 | Credential fail-fast | Bind the API key from `Maxio:ApiKey` as Basic `Username`; use the SDK-required password `x`. Validate key, subdomain, and family handle for null/blank at startup and fail closed; validate `Maxio:BaseUrl` as an absolute HTTPS URI when set. | `sdk-map.md` · Servers & auth; `YOUR CALL — not in the map` |
| 2 | Secret sourcing & rotation | Local values come from .NET user-secrets and deployments from configuration/environment. The singleton SDK client captures credentials when first resolved; rotation takes effect after process restart. | `sdk-map.md` · Getting a client; `YOUR CALL — not in the map` |
| 3 | Total timeout budget | Enforce a linked 45-second budget over each PublicApi billing request; set SDK per-attempt timeout to 10 seconds and propagate the linked cancellation token through every SDK call and page. | `dotnet-configuration-resilience` · `YOUR CALL — not in the map` |
| 4 | Write-retry ownership | `CreateCustomer` and `CreateSubscription` are POST writes; pass `RequestOptions.MaxRetries = 0` so they are sent once. GET reads may use SDK retries. The SDK defaults otherwise retry POST on 408/425/429/503. | `dotnet-configuration-resilience` · Retries |
| 5 | Idempotency & ambiguous writes | Neither create request record has a real idempotency-key member; ignore the SDK-generated `Idempotency-Key` header for deduplication. Use EF primary-key claims before each create plus stable customer/subscription `reference` values and provider lookups to reconcile uncertain outcomes. | `Requests/Customers/CreateCustomerOperationRequest.cs`; `Requests/Subscriptions/CreateSubscriptionOperationRequest.cs`; `dotnet-configuration-resilience` · Idempotency |
| 6 | Observability | Log PublicApi trace ID, operation name, status, and safe error summary. Typed error payloads expose validation/error lists rather than a provider correlation ID; do not log raw response bodies or request bodies. | `Models/CustomerErrorResponseModel.cs`; `Models/ErrorListResponseModel.cs`; `YOUR CALL — not in the map` |
| 7 | Sensitive data | Customer name/email are in the create body. Keep `Logging.LogRequestBody` false, explicitly set the SDK `LoggerFactory`, and never log the body or raw error payload. | `Models/CreateCustomer.cs`; `dotnet-getting-started` · Sensitive data |
| 8 | Environment selection | All calls resolve through `Production`. Select `ServerEnvironment.Us` for this sandbox subdomain, set `.Production.Us.Site` from `Maxio:Subdomain`, and if `Maxio:BaseUrl` is set use it verbatim for `.Production.Us.BaseUrl`. The SDK has only `Us`/`Eu` regional nodes; sandbox is selected by supplying sandbox credentials/site. No `Ebb` operation is in scope. | `sdk-map.md` · Servers & auth; `YOUR CALL — not in the map` |
| 9 | Duplicate prevention under concurrency | A process-local keyed lock serializes requests per user; EF claims use the application-user primary key for the customer link and `(userId, planHandle)` for enrollment. Stable provider references reconcile across processes and after in-memory restarts. In-memory rows themselves last only until process restart. | `AsyncKeyedLock`; `AppIdentityDbContext`; `EnsureCustomerAsync`; `EnsureSubscriptionAsync` |
| 10 | Partial results | `ListProductsForProductFamily` uses page/page-size (max 200); fetch in 200-item pages with a 100-page hard cap. If cap is reached return explicit `IsTruncated` and `NextPage`; never return a silent partial list. `ListCustomerSubscriptions` is unpaged. | `map/operations/ProductFamilies.md`; `dotnet-configuration-resilience` · Pagination; `YOUR CALL — not in the map` |
| 11 | Unknown outcomes | `CreateCustomer` transport/timeout/response-deserialization catch re-reads by the stable customer reference. `CreateSubscription` reconciles with `FindSubscription` by `eshop-subscription:{sha256(customerReference + NUL + planHandle)}`. If no subscription is visible, its claim remains pending; the next call reconciles without issuing another create until the write is settled. | `map/operations/Customers.md`; `map/operations/Subscriptions.md`; `EnsureCustomerAsync`; `EnsureSubscriptionAsync` |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | EF customer-link row keyed by application user ID. | Store rejects duplicate primary key at claim save, before any create call. | Catch duplicate-key `DbUpdateException`; read existing claim and reconcile by provider reference. | `MaxioSubscriptionService.EnsureCustomerAsync` |
| `CreateSubscription` | EF enrollment row keyed by application user ID plus plan handle. | Store rejects duplicate composite primary key at claim save, before any create call. | Catch duplicate-key `DbUpdateException`; read existing claim and reconcile by provider reference. | `MaxioSubscriptionService.EnsureSubscriptionAsync` |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` | `PerPage=200`; maximum 100 pages. | `IsTruncated=true` and `NextPage` in the plans response at the 100-page cap. | `MaxioSubscriptionService.GetPlansWithinBudgetAsync` |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `Customers.ReadCustomerByReference` | `eshop-user:{sha256(upper(trim(email)))}`. | `MaxioSubscriptionService.EnsureCustomerAsync` | Live sandbox subscribe flow found and reused the existing customer reference; no duplicate customer write was needed. |
| `CreateSubscription` | `Subscriptions.FindSubscription` | `eshop-subscription:{sha256(customerReference + NUL + planHandle)}`. | `MaxioSubscriptionService.EnsureSubscriptionAsync` | Live sandbox repeat POST returned the same subscription ID; account read showed the one active subscription. |

## Assumptions & Blockers

- **Assumption:** the recurring enrollment endpoint allows one successful enrollment per signed-in user and product. A duplicate post returns/reconciles that same enrollment; repeat enrollment after cancellation is outside this initial capability.
- **Assumption:** the PublicApi identity database is the application-owned claim store. SQL deployments preserve claims across restarts; requested in-memory local mode loses claims on restart. Customer and subscription references are deterministic from user identity and product ID so the app can re-read Maxio, while the in-memory mapping itself only lasts for the current process as the task describes.
- **Assumption:** sandbox isolation comes from loading the supplied sandbox API key and subdomain, with the optional explicit base URL override; the SDK's `Us`/`Eu` values are hosting regions, not live/sandbox modes.
- **Blockers:** none.
