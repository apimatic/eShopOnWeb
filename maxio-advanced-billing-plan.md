# Maxio integration plan

## 1. Scope & sequence

1. Bind and validate configuration; construct the SDK singleton.
2. Read the site's currency with `Sites.ReadSite` and list offered products with `ProductFamilies.ListProductsForProductFamily`.
3. Claim and resolve the customer with `Customers.ReadCustomerByReference` and `Customers.CreateCustomer`.
4. Claim and resolve enrollment with `Subscriptions.FindSubscription` and `Subscriptions.CreateSubscription`.
5. Display the customer's subscriptions with `Customers.ListCustomerSubscriptions`.

## 2. CONTRACT SHEET

Signatures are generated code, verbatim: each operation with input takes ONE request record first, built with an object initializer using that record's own properties.
Each SDK type is fully qualified by the namespace its own source path implies, not its neighbour's namespace.

| Controller · method signature | Request and body | Response and errors | Source |
| --- | --- | --- | --- |
| `Sites.ReadSite(RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | No request record or body | `MaxioAdvancedBilling.Models.SiteResponse.Site` required (`site`); `Site.Currency (currency): string?`; case B `RawError` | `sdk/dotnet/map/operations/Sites.md`, `Models/SiteResponse.cs`, `Models/Site.cs` |
| `ProductFamilies.ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: required `ProductFamilyId: string` (ID or `handle:` + handle), `Page: int` (default 1), `PerPage: int` (default 20, max 200), optional `IncludeArchived: bool?` | `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>`; required `Product` (`product`): `Handle`, `Name`, `PriceInCents`, `Interval`, `IntervalUnit`, `ArchivedAt`; case A `ListProductsForProductFamilyError.TryGetString` 404, `TryGetRawError` fallback | `sdk/dotnet/map/operations/ProductFamilies.md`, `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`, `Models/ProductResponse.cs`, `Models/Product.cs` |
| `Customers.ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest.Reference: string` required | `MaxioAdvancedBilling.Models.CustomerResponse.Customer` required; `Customer.Id: int?`; case B `RawError` | `sdk/dotnet/map/operations/Customers.md`, `Models/CustomerResponse.cs`, `Models/Customer.cs` |
| `Customers.CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest.Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?`; body `Customer (customer): CreateCustomer` required; `FirstName (first_name)`, `LastName (last_name)`, `Email (email)` strings required, `Reference (reference): string?` | `MaxioAdvancedBilling.Models.CustomerResponse.Customer.Id`; case A `CreateCustomerError.TryGetCustomerErrorResponseModel` 422, `TryGetRawError` fallback | `sdk/dotnet/map/operations/Customers.md`, `Models/CreateCustomerRequest.cs`, `Models/CreateCustomer.cs` |
| `Subscriptions.FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest.Reference: string?` | `MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription`; case A `FindSubscriptionError.TryGetNoContent` 404, `TryGetRawError` fallback | `sdk/dotnet/map/operations/Subscriptions.md`, `Models/SubscriptionResponse.cs`, `Models/Subscription.cs` |
| `Subscriptions.CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest.Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?`; body `Subscription (subscription): CreateSubscription` required; `ProductHandle (product_handle): string?`, `CustomerId (customer_id): int?`, `Reference (reference): string?`, `PaymentCollectionMethod (payment_collection_method): CollectionMethod?`. Product handle and customer ID satisfy the documented alternatives. Choose `MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance` so signup can create an invoice without a card; no custom price attributes supplied. | `SubscriptionResponse.Subscription`: `Id`, `Product`, `ProductPriceInCents`, `State`, `CurrentPeriodEndsAt`, `Currency`, `Reference`; case A `CreateSubscriptionError.TryGetErrorListResponseModel` 422, `TryGetRawError` fallback | `sdk/dotnet/map/operations/Subscriptions.md`, `Models/CreateSubscriptionRequest.cs`, `Models/CreateSubscription.cs`, `Models/Enums/CollectionMethod.cs`, `Models/Subscription.cs` |
| `Customers.ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest.CustomerId: int` required | `IReadOnlyList<SubscriptionResponse>`; case B `RawError`; no paging inputs in the contract | `sdk/dotnet/map/operations/Customers.md`, `Requests/Customers/ListCustomerSubscriptionsRequest.cs` |

All methods use `MaxioAdvancedBilling.Core.RequestOptions`, `CancellationToken`, and `options.BasicAuth`. Case B exposes status and raw content. Model enum values are returned as strings, except `MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance` (wire `remittance`) used for invoice collection. The client is `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBillingClientOptions)`, with `BasicAuthCredentials.Username` API key, `Password` literal `x`, `ServerEnvironment.Us`; `Server.Production.Us.Site` or `BaseUrl` override. SDK source: `sdk/dotnet/sdk-map.md`, `sdk/dotnet/src/MaxioAdvancedBilling/Models/Enums/CollectionMethod.cs`.

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Requested product handle belongs to current unarchived configured-family listing | `CreateSubscription` ← `ListProductsForProductFamily` | Enrollment service before claim and write |
| Customer ID belongs to the authenticated user | `CreateSubscription` ← `ReadCustomerByReference` or `CreateCustomer` | Enrollment service before write |

## 3. Trap notes

* Client lifetime, DNS, and configuration capture affect availability; **MUST load maxio-advanced-billing:dotnet-client-initialization**.
* Credential source and missing halves affect startup; **MUST load maxio-advanced-billing:dotnet-authentication**.
* Request records and envelopes affect each call; **MUST load maxio-advanced-billing:dotnet-calling-endpoints**.
* Optional and open enum fields affect returned data; **MUST load maxio-advanced-billing:dotnet-models**.
* Provider errors and malformed responses affect error boundaries; **MUST load maxio-advanced-billing:dotnet-error-handling**.
* Attempts, retries, pagination, logging and URL overrides affect correctness; **MUST load maxio-advanced-billing:dotnet-configuration-resilience**.
* Failure tests must simulate actual transport failures; **MUST load maxio-advanced-billing:dotnet-testing**.

## 4. REQUIRED READING

* maxio-advanced-billing:dotnet-client-initialization · client setup
* maxio-advanced-billing:dotnet-authentication · credentials
* maxio-advanced-billing:dotnet-calling-endpoints · provider calls
* maxio-advanced-billing:dotnet-models · models
* maxio-advanced-billing:dotnet-error-handling · error boundary
* maxio-advanced-billing:dotnet-configuration-resilience · configuration and safety
* maxio-advanced-billing:dotnet-testing · transport tests

A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| Concern | Decision |
| --- | --- |
| Credential fail-fast | Bind `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`; reject blanks at host startup. `Maxio:BaseUrl` optional. |
| Secret sourcing & rotation | Configuration/user-secrets; singleton captures options on first resolution; restart after rotation. |
| Total timeout budget | Disable retries; 10-second per-attempt timeout. Controller cancels at 30 seconds, with up to one extra 10-second reconciliation read after an uncertain write. Database operations can add time. |
| Write-retry ownership | Disable SDK retries including writes; reconcile rather than resend ambiguous writes. |
| Idempotency & ambiguous writes | Neither create request has a caller idempotency member. Claim before write, persist unique reference, reconcile by reference; never resend a claim whose result is unknown. |
| Observability | Log failures and operation names without request bodies or identity data. Provider correlation identifier not defined by these operation error shapes. |
| Sensitive data | Customer email/name and provider payment-bearing responses: explicit logger factory, request and response bodies off; no form bodies. |
| Environment selection | US Production group (`https://{site}.chargify.com`) and EU (`https://{site}.ebilling.maxio.com`); Ebb US/EU (`https://events.chargify.com/{site}`) unused. SDK has no sandbox enum: configure the sandbox site or explicit sandbox base URL. |
| Duplicate prevention | Database primary-key claims before each write. In-memory mode loses claims at restart and is development only. |
| Partial results | Product paging caps at 100 pages and reports truncation in response. Customer list has no pagination inputs. |
| Unknown outcomes | A claim survives unknown results; later read reconciles by reference. Never release a possibly completed claim. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| CreateCustomer | application identity database, customer claim keyed by user | primary key | `SubscriptionService.Claim` catches insertion exception | `SubscriptionService.Claim` → `SubscriptionService.EnsureCustomer` |
| CreateSubscription | application identity database, enrollment claim keyed by user and product | primary key | `SubscriptionService.Claim` catches insertion exception | `SubscriptionService.Claim` → `SubscriptionService.Subscribe` |

### PAGED READS

| Read | What caps it | How caller learns answer was cut short | Where in code |
| --- | --- | --- | --- |
| ListProductsForProductFamily | 100 pages of 200 | `truncated` response field | `SubscriptionService.Plans` |

### UNKNOWN OUTCOMES

| Write | Operation to re-read | Reference searched | Where in code | Test that fails connection |
| --- | --- | --- | --- | --- |
| CreateCustomer | ReadCustomerByReference | stable customer reference persisted in claim | `SubscriptionService.EnsureCustomer` catch and `SubscriptionService.Mine` | `SubscriptionServiceTests.LostResponsesAreReconciledWithoutRepeatingEitherWrite` |
| CreateSubscription | FindSubscription | stable enrollment reference persisted in claim | `SubscriptionService.Subscribe` catch and existing-claim branch | `SubscriptionServiceTests.LostResponsesAreReconciledWithoutRepeatingEitherWrite`, `UnconfirmedWriteKeepsItsClaimUntilProviderCanConfirmIt` |

## 6. Assumptions & Blockers

* User identity does not include given names; use neutral names and the local account email when creating the customer.
* SQL Server is the durable production store already used by this application; in-memory mode is intentionally ephemeral per task.
* SDK source is shipped only with the plugin and must be referenced at its installed location; builds elsewhere require that plugin and a corrected reference.

## 7. Source labels

Contract rows cite plugin-relative SDK sources. App design decisions are recorded in the readiness table. The remote handling of eventual consistency after an ambiguous write is UNVERIFIED; keep the claim unknown until a reference read positively resolves it.
