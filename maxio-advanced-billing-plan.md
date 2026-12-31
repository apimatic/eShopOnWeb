# Maxio Advanced Billing integration plan

## Scope & sequence

1. Register the plugin-local Maxio SDK, validate `Maxio` settings and region, configure its server node and API key, and expose it through DI.
2. Add subscription claim/mapping entities to the catalog database and a migration; the database owns duplicate claims before provider writes.
3. Add a Maxio application service that lists configured-family products and site currency, resolves customers by stable external reference, creates subscriptions by approved product handle, and returns current customer subscriptions.
4. Add the JWT-protected PublicApi endpoints `GET /api/subscription-plans`, `POST /api/subscriptions`, and `GET /api/my-subscriptions`.
5. Build, test idempotency/reconciliation paths, and run the sandbox flow using the PublicApi JWT endpoint.

## CONTRACT SHEET

⚠ These signatures are generated code, verbatim: every operation with input takes ONE request record as its first parameter, initialized with that record's own property names; an operation with no input takes none.

⚠ Every SDK type is fully qualified from the namespace implied by the source path listed for THAT type, never from a neighboring type's namespace.

| Controller property | Method signature | Request record + members | Body model + fields | Response envelope + fields read | Errors | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `ProductFamilies` | `Task<IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>> ListProductsForProductFamily(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: `ProductFamilyId: string` required (family handle is prefixed with `handle:`); `Page: int` optional/default 1; `PerPage: int` optional/default 20, max 200; `IncludeArchived: bool?` optional, set true so archived plans can be filtered explicitly. Other date/filter/include fields omitted. | none | Each `ProductResponse.Product (product): MaxioAdvancedBilling.Models.Product` required; read `Id: int?`, `Name: string?`, `Handle: string?`, `PriceInCents: long?`, `Interval: int?`, `IntervalUnit: MaxioAdvancedBilling.Models.Enums.IntervalUnit?`, and `ArchivedAt: DateTimeOffset?`. | Case A `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`; `TryGetString(out string?)` [404], `TryGetRawError` fallback. | Page-based; cap at 10 pages of 200 and return `IsTruncated` to callers if more remain. | `map/operations/ProductFamilies.md`; `src/MaxioAdvancedBilling/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `src/MaxioAdvancedBilling/Models/ProductResponse.cs`; `src/MaxioAdvancedBilling/Models/Product.cs`; `src/MaxioAdvancedBilling/Models/Enums/IntervalUnit.cs`; `src/MaxioAdvancedBilling/Errors/ListProductsForProductFamilyError.cs` |
| `Sites` | `Task<MaxioAdvancedBilling.Models.SiteResponse> ReadSite(MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | none | none | `SiteResponse.Site (site): MaxioAdvancedBilling.Models.Site?`; read `Currency: string?`, `Test: bool?`, and `RelationshipInvoicingEnabled: bool?`. | Case B `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>` (`StatusCode`, `ReadAsString`, `ReadAsJson<T>`). | none | `map/operations/Sites.md`; `src/MaxioAdvancedBilling/Models/SiteResponse.cs`; `src/MaxioAdvancedBilling/Models/Site.cs` |
| `Customers` | `Task<MaxioAdvancedBilling.Models.CustomerResponse> ReadCustomerByReference(MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`: `Reference: string` required. | none | `CustomerResponse.Customer (customer): MaxioAdvancedBilling.Models.Customer` required; read `Id: int?`, `Reference: string?`, `Email: string?`. | Case B `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; use `StatusCode` to distinguish 404. | none | `map/operations/Customers.md`; `src/MaxioAdvancedBilling/Requests/Customers/ReadCustomerByReferenceRequest.cs`; `src/MaxioAdvancedBilling/Models/CustomerResponse.cs`; `src/MaxioAdvancedBilling/Models/Customer.cs` |
| `Customers` | `Task<MaxioAdvancedBilling.Models.CustomerResponse> CreateCustomer(MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest`: `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?` optional. | `CreateCustomerRequest.Customer (customer): MaxioAdvancedBilling.Models.CreateCustomer` required; `FirstName: string` required, `LastName: string` required, `Email: string` required, `Reference: string?` optional. | `CustomerResponse.Customer`; read `Id: int?`, `Reference: string?`, `Email: string?`. | Case A `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`; `TryGetCustomerErrorResponseModel(out MaxioAdvancedBilling.Models.CustomerErrorResponseModel?)` [422], `TryGetRawError` fallback. | none | `map/operations/Customers.md`; `src/MaxioAdvancedBilling/Requests/Customers/CreateCustomerOperationRequest.cs`; `src/MaxioAdvancedBilling/Models/CreateCustomerRequest.cs`; `src/MaxioAdvancedBilling/Models/CreateCustomer.cs`; `src/MaxioAdvancedBilling/Models/CustomerResponse.cs`; `src/MaxioAdvancedBilling/Models/Customer.cs`; `src/MaxioAdvancedBilling/Errors/CreateCustomerError.cs`; `src/MaxioAdvancedBilling/Models/CustomerErrorResponseModel.cs` |
| `Subscriptions` | `Task<MaxioAdvancedBilling.Models.SubscriptionResponse> CreateSubscription(MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest`: `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?` optional. | `CreateSubscriptionRequest.Subscription (subscription): MaxioAdvancedBilling.Models.CreateSubscription` required; set `ProductHandle: string?`, `CustomerId: int?`, `Reference: string?`, and `PaymentCollectionMethod: MaxioAdvancedBilling.Models.Enums.CollectionMethod?` (optional; set to a non-card method matching the site's invoicing architecture). | `SubscriptionResponse.Subscription (subscription): MaxioAdvancedBilling.Models.Subscription?`; read `Id: int?`, `Reference: string?`, `State: MaxioAdvancedBilling.Models.Enums.SubscriptionState?`, `ProductPriceInCents: long?`, `Currency: string?`, `CurrentPeriodEndsAt: DateTimeOffset?` (next scheduled billing date), `NextAssessmentAt: DateTimeOffset?` fallback, nested `MaxioAdvancedBilling.Models.Product?` `Name`/`Handle`, and nested `MaxioAdvancedBilling.Models.Customer?` `Id`. | Case A `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`; `TryGetErrorListResponseModel(out MaxioAdvancedBilling.Models.ErrorListResponseModel?)` [422], `TryGetRawError` fallback. | none | `map/operations/Subscriptions.md`; `src/MaxioAdvancedBilling/Requests/Subscriptions/CreateSubscriptionOperationRequest.cs`; `src/MaxioAdvancedBilling/Models/CreateSubscriptionRequest.cs`; `src/MaxioAdvancedBilling/Models/CreateSubscription.cs`; `src/MaxioAdvancedBilling/Models/SubscriptionResponse.cs`; `src/MaxioAdvancedBilling/Models/Subscription.cs`; `src/MaxioAdvancedBilling/Models/Product.cs`; `src/MaxioAdvancedBilling/Models/Customer.cs`; `src/MaxioAdvancedBilling/Models/Enums/SubscriptionState.cs`; `src/MaxioAdvancedBilling/Models/Enums/CollectionMethod.cs`; `src/MaxioAdvancedBilling/Errors/CreateSubscriptionError.cs`; `src/MaxioAdvancedBilling/Models/ErrorListResponseModel.cs` |
| `Subscriptions` | `Task<MaxioAdvancedBilling.Models.SubscriptionResponse> FindSubscription(MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest`: `Reference: string?` optional (set to the deterministic stored reference). | none | `SubscriptionResponse.Subscription`; read the same fields as `CreateSubscription`. | Case A `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`; `TryGetNoContent(out MaxioAdvancedBilling.Core.ErrorResponse.RawError?)` [404], `TryGetRawError` fallback. | none | `map/operations/Subscriptions.md`; `src/MaxioAdvancedBilling/Requests/Subscriptions/FindSubscriptionRequest.cs`; `src/MaxioAdvancedBilling/Models/SubscriptionResponse.cs`; `src/MaxioAdvancedBilling/Models/Subscription.cs`; `src/MaxioAdvancedBilling/Models/Product.cs`; `src/MaxioAdvancedBilling/Models/Customer.cs`; `src/MaxioAdvancedBilling/Models/Enums/SubscriptionState.cs`; `src/MaxioAdvancedBilling/Errors/FindSubscriptionError.cs` |
| `Customers` | `Task<IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>> ListCustomerSubscriptions(MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest`: `CustomerId: int` required. | none | Each inner `Subscription`: `Id: int?`, `Reference: string?`, `State: MaxioAdvancedBilling.Models.Enums.SubscriptionState?`, `ProductPriceInCents: long?`, `Currency: string?`, `CurrentPeriodEndsAt: DateTimeOffset?`, `NextAssessmentAt: DateTimeOffset?` fallback, nested `Product: MaxioAdvancedBilling.Models.Product?` name/handle. | Case B `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`. | none | `map/operations/Customers.md`; `src/MaxioAdvancedBilling/Requests/Customers/ListCustomerSubscriptionsRequest.cs`; `src/MaxioAdvancedBilling/Models/SubscriptionResponse.cs`; `src/MaxioAdvancedBilling/Models/Subscription.cs`; `src/MaxioAdvancedBilling/Models/Product.cs`; `src/MaxioAdvancedBilling/Models/Enums/SubscriptionState.cs` |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| A requested `ProductHandle` must be one of the products returned for the configured product family. | `CreateSubscription` ← `ListProductsForProductFamily` | Maxio subscription service checks the refreshed family product handles before calling `CreateSubscription`. |
| `CustomerId` passed to subscription creation must be the Maxio customer resolved/created for the authenticated eShop user. | `CreateSubscription` ← `ReadCustomerByReference` / `CreateCustomer` | Maxio subscription service takes the ID only from its customer-resolution result. |
| `PaymentCollectionMethod` must match the site's billing architecture so enrollment does not require an automatic card charge. | `CreateSubscription` ← `ReadSite` | Maxio subscription service selects `invoice` for legacy statements sites and `remittance` when `RelationshipInvoicingEnabled` is true. |
| A recovery lookup reference must be the deterministic reference recorded before the corresponding create call. | `FindSubscription` ← `CreateSubscription` | Subscription claim row stores the reference before the call and is used for reconciliation. |

### Client construction, auth, and server facts

- Root namespace `MaxioAdvancedBilling`; client `MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBillingClientOptions)`.
- Client options use `MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = API key, Password = "x" }`; region is `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` or `.Eu` from `MAXIO_ENVIRONMENT`.
- The SDK has `Production` and `Ebb` server groups, each with `Us` and `Eu` environment members. This scope calls only `Production`; its US template is `https://{site}.chargify.com` and EU template is `https://{site}.ebilling.maxio.com`. Set the matching node's `Site` to `Maxio:Subdomain`; if `Maxio:BaseUrl` is set, assign it verbatim to that node's `BaseUrl`. The SDK has no sandbox region; `ReadSite.Test == true` gates every write.
- SDK client is long lived and uses `IHttpClientFactory`; its `HttpClient.Timeout` is infinite, SDK per-attempt timeout is 30 seconds, and read retries are limited to one. The service applies a linked 60-second request budget, plus at most 15 seconds for one bounded reference reconciliation after a canceled write. Maxio writes set request `MaxRetries = 0` because the SDK's injected `Idempotency-Key` is not a provider idempotency claim.
- Request bodies include customer personal data. Assign the SDK logger factory explicitly and keep body logging disabled.
- `MaxioAdvancedBilling.Models.Enums.CollectionMethod` accepted values from source: `automatic`, `remittance`, `prepaid`, `invoice`. This integration sends `remittance` for `RelationshipInvoicingEnabled == true`, otherwise `invoice`; it never requests automatic card collection.
- Subscription DTO `NextBillingDate` uses `CurrentPeriodEndsAt`, whose model doc describes the next regularly scheduled charge; `NextAssessmentAt` is a fallback for responses missing the period end.

### Trap notes

- Client setup and keeping the generated client long lived → `MUST load maxio-advanced-billing:dotnet-client-initialization`.
- Basic auth expects the key as username and literal `x` as password; missing auth must fail at startup → `MUST load maxio-advanced-billing:dotnet-authentication`.
- Request records and enveloped bodies are easy to mis-shape; writes have no caller-owned provider idempotency member → `MUST load maxio-advanced-billing:dotnet-calling-endpoints`.
- Product, subscription, site, and customer response members are model-shaped and nullable beneath envelopes → `MUST load maxio-advanced-billing:dotnet-models`.
- Collection method options are open-string enum values and site architecture controls which non-card value is valid → `MUST load maxio-advanced-billing:dotnet-models`.
- Typed 422s, raw 404s, network failures, and timeouts have different recovery behavior → `MUST load maxio-advanced-billing:dotnet-error-handling`.
- Product-family listing is paged; SDK server-node override and write retry settings affect traffic → `MUST load maxio-advanced-billing:dotnet-configuration-resilience`.
- Stubbed provider calls must capture bodies inside the handler and prove writes are not resent on transport failure → `MUST load maxio-advanced-billing:dotnet-testing`.

### PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle` bind from `IConfiguration`; the API key comes from PublicApi .NET user-secrets locally and the deployment secret provider in hosted environments. All three blank values fail startup. Root `MAXIO_ENVIRONMENT` must also parse as `Us` or `Eu` or startup fails. |
| 2 | Secret sourcing & rotation | `AddMaxioAdvancedBillingClient` registers one singleton SDK client and builds its options on first resolution. User-secrets or the deployment secret provider supplies the key; rotation takes effect after process restart. |
| 3 | Total timeout budget | The SDK's 30-second timeout bounds one attempt; reads retry once and writes do not retry. `MaxioSubscriptionService` links request cancellation to a 60-second total budget; canceled/ambiguous writes get one 15-second bounded reconciliation. The maximum request path is 75 seconds including that reconciliation. |
| 4 | Retry decision, reads and writes | GET operations keep one retry through `RetryOptions.MaxRetries = 1`; both create operations pass `RequestOptions.MaxRetries = 0`. |
| 5 | Idempotency & ambiguous writes | Neither `CreateCustomer` nor `CreateSubscription` has a provider idempotency member in its body model. Each has a deterministic provider reference and a pre-write local primary-key claim; after an unknown outcome, the service re-reads by that reference and leaves the claim pending if unresolved. |
| 6 | Observability | SDK body/header logging is off and uses `NullLoggerFactory`. A provider 422 logs only HTTP status and validation-error count; this generated contract exposes no provider correlation id in that error body, so none is copied to application logs. |
| 7 | Sensitive data | `CreateCustomer` carries the user's email. Request-body logging remains off, the SDK logger factory is explicit, and no form-body deny-list is needed because these calls send JSON bodies only. |
| 8 | Environment selection | The SDK declares Production and Ebb server groups, each with Us and Eu nodes. This feature uses Production only; deployment sets `MAXIO_ENVIRONMENT` to `Us` or `Eu`, `Maxio:Subdomain`, and optionally the verbatim `Maxio:BaseUrl`. There is no SDK sandbox node, so provider writes require `ReadSite.Test == true`. |
| 9 | Duplicate prevention under concurrency | Customer claims use `MaxioCustomerLink.UserId` as the primary key; subscription claims use `(UserId, ProductHandle)`. Both are saved before their SDK create call. See DUPLICATE CLAIMS below. |
| 10 | Partial results | The plan response includes `IsTruncated`; the service stops after ten 200-product pages and refuses subscription writes if it cannot validate the complete catalog. |
| 11 | Unknown outcomes | A customer write is reconciled by `ReadCustomerByReference`; a subscription write by `FindSubscription`. Transport-failure tests assert one POST attempt per write. |
| 12 | Missing local records | `GET /api/my-subscriptions` looks up the authenticated user's deterministic customer reference before returning an empty list and queries subscriptions directly from Maxio once the customer is found. |

### Assumptions & Blockers

- Blockers: none. The eShop catalog database is the claim store; a SQL migration is included, and the in-memory provider retains claims only for a running process.
- Major design choice: API writes are allowed only when `ReadSite` reports `Test == true`, keeping development/testing bound to a sandbox site.
- `YOUR CALL — not in the map`: Identity users have no first/last name fields. Create required Maxio customer name fields as `eShop` / `Shopper` and use the identity email as the customer email; the customer reference is the stable eShop user ID.
- `YOUR CALL — not in the map`: permit one idempotent subscription per authenticated user and product handle; retain uncertain claims and reconcile by deterministic subscription reference instead of automatically repeating a possibly accepted write.
- Build dependency: the plugin ships this SDK as source and it is not published. The project reference points to this machine's plugin cache, so another machine/CI needs the plugin installed and the project reference re-pointed.

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| Create customer | Catalog database `MaxioCustomerLink`, primary key `UserId` | Database primary-key conflict on `SaveChangesAsync` | Catch `DbUpdateException`, reload existing row and reconcile/read it | `GetOrCreateCustomerAsync`: add/save claim before `_client.Customers.CreateCustomer`. |
| Create subscription | Catalog database `MaxioSubscriptionLink`, composite primary key `(UserId, ProductHandle)` | Database primary-key conflict on `SaveChangesAsync` | Catch `DbUpdateException`, reload row; return complete result or report pending reconciliation | `ClaimSubscriptionAsync`: add/save claim before `_client.Subscriptions.CreateSubscription`. |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` | `ReadProductCatalogAsync` requests pages 1–10 with `PerPage = 200` | `SubscriptionPlansResponse.IsTruncated` becomes true when page 10 is full | `MaxioSubscriptionService.ReadProductCatalogAsync` |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference` | Deterministic eShop user reference stored on the customer claim | `GetOrCreateCustomerAsync` catches `SdkException` from the POST and calls `ReconcileCustomerOutcomeAsync`, which invokes `TryReadCustomerByReferenceAsync`. | `MaxioSubscriptionServiceTests.CustomerCreateConnectionFailureDoesNotResendCreate` throws `HttpRequestException` from the stub handler and asserts one customer POST. |
| `CreateSubscription` | `FindSubscription` | Deterministic eShop user + product handle reference stored on the subscription claim | `SubscribeAsync` catches `SdkException` from the POST and calls `ReconcileSubscriptionOutcomeAsync`, which invokes `FindSubscriptionByReferenceAsync`. | `MaxioSubscriptionServiceTests.SubscriptionCreateConnectionFailureDoesNotResendCreate` throws `HttpRequestException` from the stub handler and asserts one subscription POST. |

### Missing local records

- If the local customer link is absent, `ReadCustomerByReference` must run before `GET /api/my-subscriptions` can return an empty list; a provider customer with no local row is reconciled into the claim store.
- If the local subscription link is absent, `ListCustomerSubscriptions` is still authoritative for the authenticated Maxio customer; the endpoint does not infer `none` from local storage.

### REQUIRED READING

- `maxio-advanced-billing:dotnet-client-initialization`
- `maxio-advanced-billing:dotnet-authentication`
- `maxio-advanced-billing:dotnet-calling-endpoints`
- `maxio-advanced-billing:dotnet-models`
- `maxio-advanced-billing:dotnet-error-handling`
- `maxio-advanced-billing:dotnet-configuration-resilience`
- `maxio-advanced-billing:dotnet-testing`
