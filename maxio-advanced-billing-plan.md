# Maxio subscription integration

## Scope and sequence

| Step | Operations | Repository pattern |
| --- | --- | --- |
| Configure sandbox client | Basic auth, named HTTP transport and options | `src/PublicApi/Program.cs` |
| Browse and validate a plan | `ListProductsForProductFamily`, `ReadSite` | `src/PublicApi/CatalogBrandEndpoints/CatalogBrandListEndpoint.cs` |
| Ensure a customer and subscribe | `ReadCustomerByReference`, `CreateCustomer`, `FindSubscription`, `CreateSubscription` | `src/PublicApi/AuthEndpoints/AuthenticateEndpoint.cs` and `src/Infrastructure/Data/CatalogContext.cs` |
| Read account subscriptions | `ReadCustomerByReference`, `ListCustomerSubscriptions` | JWT authorization in `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` |

## CONTRACT SHEET

Signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter, built with an initializer using the record's property names. An operation with no inputs takes none.
Every SDK type belongs to the namespace of its own declaring file, as named by the map.

`RequestOptions` is `MaxioAdvancedBilling.Core.RequestOptions`. The table uses `MaxioAdvancedBilling` as the common SDK namespace prefix. All operations use the Production group and Basic auth.

| Controller and method signature | Input and body used | Response used | Error and pagination | Source under `sdk/dotnet/` |
| --- | --- | --- | --- | --- |
| `ProductFamilies.ListProductsForProductFamily(Requests.ProductFamilies.ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `ProductFamilyId: string` required, `handle:` prefix allowed. `Page: int` default 1, `PerPage: int` up to 200, `IncludeArchived: bool?` | `IReadOnlyList<Models.ProductResponse>` with required `Product (product): Models.Product`. Optional `Handle (handle): string?`, `Name (name): string?`, `Description (description): string?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): Models.Enums.IntervalUnit?`, `PriceInCents (price_in_cents): long?`, `ArchivedAt (archived_at): DateTimeOffset?`, `RequireCreditCard (require_credit_card): bool?`, `RequireBillingAddress (require_billing_address): bool?`, `RequireShippingAddress (require_shipping_address): bool?` | A `Errors.ListProductsForProductFamilyError`, `TryGetString` 404, `TryGetRawError` fallback. Manual page loop until empty. | `map/operations/ProductFamilies.md`, its named request, `Models/ProductResponse.cs`, `Models/Product.cs` |
| `Sites.ReadSite(RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | No input | `Models.SiteResponse` with required `Site (site): Models.Site`, optional `Currency (currency): string?` and `Test (test): bool?` | B `Core.ErrorResponse.RawError`. Unpaged. | `map/operations/Sites.md`, `Models/SiteResponse.cs`, `Models/Site.cs` |
| `Customers.ReadCustomerByReference(Requests.Customers.ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Reference: string` required | `Models.CustomerResponse` with required `Customer (customer): Models.Customer`, optional `Id (id): int?` and `Reference (reference): string?` | B `Core.ErrorResponse.RawError`. Unpaged. | `map/operations/Customers.md`, `Api/Customers.cs`, its named request, `Models/CustomerResponse.cs`, `Models/Customer.cs` |
| `Customers.CreateCustomer(Requests.Customers.CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Body: Models.CreateCustomerRequest?` with required `Customer (customer): Models.CreateCustomer`. Required `FirstName (first_name): string`, `LastName (last_name): string`, `Email (email): string`. Set optional `Reference (reference): string?`. Other optional profile fields omitted. | Same customer envelope and fields as reference lookup | A `Errors.CreateCustomerError`, `TryGetCustomerErrorResponseModel` 422 with `Models.CustomerErrorResponseModel`, `TryGetRawError` fallback. Unpaged. | `map/operations/Customers.md`, `Api/Customers.cs`, its named request and model files |
| `Subscriptions.FindSubscription(Requests.Subscriptions.FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Reference: string?`, set to the enrollment reference | `Models.SubscriptionResponse` with optional `Subscription (subscription): Models.Subscription`. Optional `Id (id): int?`, `Reference (reference): string?`, `Customer (customer): Models.Customer?`, `Product (product): Models.Product?`, `State (state): Models.Enums.SubscriptionState?`, `ProductPriceInCents (product_price_in_cents): long?`, `Currency (currency): string?`, `NextAssessmentAt (next_assessment_at): DateTimeOffset?`. | A `Errors.FindSubscriptionError`, `TryGetNoContent` 404 with `Core.ErrorResponse.RawError`, `TryGetRawError` fallback. Unpaged. | `map/operations/Subscriptions.md`, `Api/Subscriptions.cs`, its named request, `Models/SubscriptionResponse.cs`, `Models/Subscription.cs` |
| `Subscriptions.CreateSubscription(Requests.Subscriptions.CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Body: Models.CreateSubscriptionRequest?` with required `Subscription (subscription): Models.CreateSubscription`. Set optional `ProductHandle (product_handle): string?`, `CustomerId (customer_id): int?`, `Reference (reference): string?`. The handle satisfies the product requirement and customer ID satisfies the customer requirement. Omit alternate product/customer identifiers, payment fields and price overrides. | Same subscription envelope and fields as reference lookup | A `Errors.CreateSubscriptionError`, `TryGetErrorListResponseModel` 422 with `Models.ErrorListResponseModel`, `TryGetRawError` fallback. Unpaged. | `map/operations/Subscriptions.md`, `Api/Subscriptions.cs`, its named request and model files |
| `Customers.ListCustomerSubscriptions(Requests.Customers.ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `CustomerId: int` required | `IReadOnlyList<Models.SubscriptionResponse>`, with the same subscription fields as reference lookup. Products can be null. | B `Core.ErrorResponse.RawError`. Unpaged. | `map/operations/Customers.md`, `Api/Customers.cs`, its named request and subscription model files |

| Shared contract | Source |
| --- | --- |
| `Models.Enums.IntervalUnit` declares `Day` and `Month`. `Models.Enums.SubscriptionState` is open and declares `Pending` and `FailedToCreate`. Preserve the provider's `.Value` for both enum types. | `Models/Enums/IntervalUnit.cs`, `Models/Enums/SubscriptionState.cs`, `dotnet-models` |
| Cardless enrollment sets `PaymentCollectionMethod (payment_collection_method): Models.Enums.CollectionMethod?`. Read `Site.RelationshipInvoicingEnabled (relationship_invoicing_enabled): bool?`. Use `CollectionMethod.Remittance` for relationship invoicing and `CollectionMethod.Invoice` for legacy statements. | `Models/CreateSubscription.cs`, `Models/Site.cs`, `Models/Enums/CollectionMethod.cs` |
| `MaxioAdvancedBillingClient(HttpClient httpClient, MaxioAdvancedBillingClientOptions options)`, registered with `AddMaxioAdvancedBillingClient`. `Core.Authentication.Basic.BasicAuthCredentials` takes the API key as username and `x` as password. `Servers.ServerEnvironment.Us` uses `Server.Production.Us.Site` or `.BaseUrl`; EU has a separate Production node. Ebb is out of scope. | `sdk-map.md`, Servers & auth |
| Both create records have a body and no caller-supplied idempotency header. Customer reference is documented as unique. Subscription reference is documented for lookup without a uniqueness guarantee. | `Api/Customers.cs`, `Api/Subscriptions.cs`, named request and body files |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The requested handle must be offered in the configured family and eligible for the cardless flow. | `CreateSubscription` ← `ListProductsForProductFamily` | `SubscriptionBilling.SubscribeAsync` uses the same eligibility predicate as the plan endpoint before any write. |
| Customer ids used for reads and enrollment come from the authenticated user's deterministic customer reference. | `CreateSubscription`, `ListCustomerSubscriptions` ← `ReadCustomerByReference`, `CreateCustomer` | `SubscriptionBilling` only accepts a server-resolved Identity user and validates the returned ownership. |

## Trap notes

- Client startup can appear healthy with misconfigured credentials. **MUST load maxio-advanced-billing:dotnet-authentication**
- Client lifetime and server option selection affect connection reuse and which host receives a request. **MUST load maxio-advanced-billing:dotnet-client-initialization**
- Positional arguments can bind to the wrong operation parameters. **MUST load maxio-advanced-billing:dotnet-calling-endpoints**
- Assuming closed enum values or non-null subscription fields can lose valid account records. **MUST load maxio-advanced-billing:dotnet-models**
- A failed write may have reached Maxio, and an API status and transport failure need different handling. **MUST load maxio-advanced-billing:dotnet-error-handling**
- Default retry, timeout, pagination and logging behavior can duplicate writes, stall users or log personal data. **MUST load maxio-advanced-billing:dotnet-configuration-resilience**
- Test both write paths after the provider commits and the client loses the response. **MUST load maxio-advanced-billing:dotnet-testing**

## REQUIRED READING

- `maxio-advanced-billing:dotnet-getting-started` · SDK install and map
- `maxio-advanced-billing:dotnet-client-initialization` · DI and transport
- `maxio-advanced-billing:dotnet-authentication` · credentials and validation
- `maxio-advanced-billing:dotnet-calling-endpoints` · requests and responses
- `maxio-advanced-billing:dotnet-models` · open enums and model shape
- `maxio-advanced-billing:dotnet-error-handling` · SDK failure boundary
- `maxio-advanced-billing:dotnet-configuration-resilience` · deadlines, retries and logging
- `maxio-advanced-billing:dotnet-testing` · HTTP transport tests

a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## PRODUCTION READINESS

| Concern | Decision |
| --- | --- |
| Credential fail-fast | Validate the configured `Maxio` section at startup. With the section absent, keep the optional subscription capability unavailable. |
| Secret sourcing and rotation | Development user-secrets populated from the supplied environment. Singleton client captures the value on first resolution. Restart after rotation. |
| Total timeout | `SubscriptionApi.RunAsync` applies a linked 30-second request budget including retries and reconciliation. Read attempts have 5 seconds and writes have 12 seconds. |
| Retry | One retry for reads and zero for either create. |
| Idempotency | Deterministic shopper and shopper/plan references with atomic local claims. Reconcile by reference on ambiguous writes. |
| Observability | Log SDK operation category and HTTP status at warning level without request or response bodies. No correlation identifier is declared on either write's error model. Use the local claim reference for unresolved write diagnostics. |
| Sensitive data | Disable SDK payload logging and set an explicit logger factory. Requests contain customer email and no form body. |
| Environment | `MaxioConfiguration.AddSubscriptionBilling` configures the Production group's default regional node with sandbox credentials for development and testing. A configured `Maxio:BaseUrl` controls that node's base URL directly. Ebb is out of scope. |
| Concurrency | SQL Server primary key rejects another instance's claim. The in-memory provider enforces the same key during a run. |
| Partial results | An exhausted plan page limit fails the request without serving a partial list. |
| Unknown outcomes | Re-read immediately when possible, hold unresolved claims and re-read on later requests. Release confirmed rejections. |
| Missing local data | Account and replay always consult Maxio by reference. Claims do not determine billing state. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects a second claim | Where caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | Catalog DB billing write table | Primary key for destination and customer reference | `BillingWriteStore.TryAcquireAsync` | `SubscriptionBilling.EnsureAsync` calls `BillingWriteStore.TryAcquireAsync` before `Customers.CreateCustomer` in `SubscribeAsync`. |
| `CreateSubscription` | Catalog DB billing write table | Primary key for destination and enrollment reference | `BillingWriteStore.TryAcquireAsync` | `SubscriptionBilling.EnsureAsync` calls `BillingWriteStore.TryAcquireAsync` before `Subscriptions.CreateSubscription` in `SubscribeAsync`. |

### PAGED READS

| Read | Cap | API outcome at cap | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` | 20 pages of up to 200 products | HTTP 502 without a partial plan list | `SubscriptionBilling.ListOfferedProductsAsync` |

### UNKNOWN OUTCOMES

| Write | Re-read operation | Reference | Where in the code | Test |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference` | App Identity user id reference | `SubscriptionBilling.EnsureAsync` immediately calls `FindCustomerAsync` through its reconciliation callback. | `SubscriptionFlowTest.ConcurrentEnrollmentCreatesOnceAndRecoversLostResponses(true)` |
| `CreateSubscription` | `FindSubscription` | App Identity user and family/plan handle reference | `SubscriptionBilling.EnsureAsync` immediately calls `FindSubscriptionAsync` through its reconciliation callback. | `SubscriptionFlowTest.ConcurrentEnrollmentCreatesOnceAndRecoversLostResponses(true)` |

## Assumptions and blockers

- `SubscriptionBilling.SubscribeAsync` treats repeated enrollment of the same shopper and plan as a replay and allows enrollment in another offered plan. `EnsureAsync` retains unresolved claims until Maxio confirms an outcome or an operator verifies the missing write and releases its claim.
- `SubscriptionBilling.SubscribeAsync` uses neutral names for Maxio customers and the existing Identity email address because Identity has no given and family names.
- Sandbox verification confirmed cardless active enrollments and next assessment dates with remittance. Automatic collection returned a rejection for a first enrollment. `VerifyCustomer` and `VerifySubscription` validate ownership and identifiers before trusting a create or lookup reply.
- The untouched `Everything.sln` built and ran tests. Four PublicApi JWT catalog tests and five storefront functional tests failed before implementation.
