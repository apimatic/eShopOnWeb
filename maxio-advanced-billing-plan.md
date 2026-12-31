# Maxio Advanced Billing integration plan

## 1. Scope & sequence

1. List offered products with `ListProductsForProductFamily` and validate the requested handle against that list.
2. Claim the user before `ReadCustomerByReference` / `CreateCustomer`; reconcile uncertain creation using the reference.
3. Claim the user and plan before `FindSubscription` / `CreateSubscription`; reconcile uncertain creation using the subscription reference.
4. Retrieve the customer's subscriptions using `ListSubscriptions`; return provider state and pricing.

## 2. CONTRACT SHEET

Signatures are generated code, verbatim: each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

| Controller and signature | Inputs and response | Errors, paging, source |
| --- | --- | --- |
| `ProductFamilies.ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: `ProductFamilyId: string` required, `Page: int`, `PerPage: int`; `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>` → required `Product` with `Id`, `Handle`, `Name`, `PriceInCents`, `Interval`, `IntervalUnit`, `ArchivedAt` | A: `ListProductsForProductFamilyError.TryGetString` 404, raw fallback; page/per-page (defaults 1/20, max 200); `map/operations/ProductFamilies.md`, `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`, `Models/Product.cs` |
| `Customers.ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest.Reference: string` required; `MaxioAdvancedBilling.Models.CustomerResponse.Customer.Id`, `Reference` | B raw; no paging; `map/operations/Customers.md`, `Requests/Customers/ReadCustomerByReferenceRequest.cs`, `Models/Customer.cs` |
| `Customers.CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest.Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?`; required `Customer (customer): CreateCustomer` with required `FirstName (first_name)`, `LastName (last_name)`, `Email (email)` and optional `Reference (reference)`; response `CustomerResponse.Customer.Id` | A: `CreateCustomerError.TryGetCustomerErrorResponseModel` 422, raw fallback; no request idempotency key; `map/operations/Customers.md`, `Models/CreateCustomer.cs`, `Requests/Customers/CreateCustomerOperationRequest.cs` |
| `Subscriptions.CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest.Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?`; required `Subscription (subscription): CreateSubscription`, with `ProductHandle (product_handle): string?`, `CustomerId (customer_id): int?`, `Reference (reference): string?`; response `SubscriptionResponse.Subscription` with `Id`, `State`, `CurrentPeriodEndsAt`, `ProductPriceInCents`, `Product`, `Currency`, `Reference` | A: `CreateSubscriptionError.TryGetErrorListResponseModel` 422, raw fallback; no request idempotency key; `map/operations/Subscriptions.md`, `Models/CreateSubscription.cs`, `Requests/Subscriptions/CreateSubscriptionOperationRequest.cs`, `Models/Subscription.cs` |
| `Subscriptions.FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest.Reference: string?`; response `SubscriptionResponse.Subscription` | A: `FindSubscriptionError.TryGetNoContent` 404, raw fallback; no paging; `map/operations/Subscriptions.md` |
| `Subscriptions.ListSubscriptions(ListSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.ListSubscriptionsRequest.CustomerId: int?`, `Page: int`, `PerPage: int`; response list of `SubscriptionResponse` | B raw; page/per-page default 1/20 max 200; `map/operations/Subscriptions.md`, `Requests/Subscriptions/ListSubscriptionsRequest.cs` |

Required semantic inputs are product handle or ID and customer ID, customer reference or attributes; the integration sends product handle and customer ID. Sandbox testing established that cardless paid subscriptions require `PaymentCollectionMethod (payment_collection_method) = CollectionMethod.Remittance` (`remittance`); see `Models/Enums/CollectionMethod.cs`. It omits payment profile and other optional attributes. `SubscriptionState` is an open string enum; `Value` is the provider value (`Models/Enums/SubscriptionState.cs`).

Client: `MaxioAdvancedBilling.MaxioAdvancedBillingClient`, Basic auth `MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials` (username is API key, password `x`), `ServerEnvironment.Us`; Production and Ebb groups both have Us and Eu; this integration uses Production only. Us is `https://{site}.chargify.com`, Eu is `https://{site}.ebilling.maxio.com`; Ebb is `https://events.chargify.com/{site}` for both. No separate sandbox environment is declared; sandbox site credentials and subdomain select the sandbox. `Maxio:BaseUrl` overrides Production. Source: `sdk-map.md`.

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Requested plan handle must appear in the configured family's offered products | `CreateSubscription` ← `ListProductsForProductFamily` | Before `CreateSubscription` |

## 3. Trap notes

- Construction and DNS lifetime affect long-running hosts. MUST load maxio-advanced-billing:dotnet-client-initialization
- Missing Basic credential halves fail late. MUST load maxio-advanced-billing:dotnet-authentication
- Envelopes and generated input records differ from flat calls. MUST load maxio-advanced-billing:dotnet-calling-endpoints
- Open string enums and required envelopes need correct handling. MUST load maxio-advanced-billing:dotnet-models
- Typed, raw and malformed errors have different paths. MUST load maxio-advanced-billing:dotnet-error-handling
- Retries, total timeouts, pagination and logging can expose data or repeat writes. MUST load maxio-advanced-billing:dotnet-configuration-resilience
- Network failure must be simulated below the SDK. MUST load maxio-advanced-billing:dotnet-testing

## 4. REQUIRED READING

- maxio-advanced-billing:dotnet-client-initialization — construction
- maxio-advanced-billing:dotnet-authentication — credentials
- maxio-advanced-billing:dotnet-calling-endpoints — requests
- maxio-advanced-billing:dotnet-models — models
- maxio-advanced-billing:dotnet-error-handling — error boundary
- maxio-advanced-billing:dotnet-configuration-resilience — retries and logging
- maxio-advanced-billing:dotnet-testing — tests

A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| Concern | Decision |
| --- | --- |
| Credential fail-fast | Bind `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle` and optional `Maxio:BaseUrl` from configuration; validate at startup. |
| Secret sourcing & rotation | User secrets / configuration; singleton captures options on resolution, restart for rotation. |
| Total timeout budget | 5 seconds per attempt, one read retry, a 15-second total token per provider call. |
| Retry decision | One read retry; `MaxRetries = 0` on writes. |
| Idempotency & ambiguous writes | Both writes have no request key; durable pre-write claims and reference lookup. Never repeat an uncertain write solely on a 404. |
| Observability | Log failures without bodies or personal data; correlation headers where available. |
| Sensitive data | Customer email and name are personal; request-body logging disabled, explicit logger factory; no form data sent. |
| Environment selection | Only Production group is used; sandbox is selected by site and credentials. Us/Eu and Ebb are documented above; base override is verbatim. |
| Duplicate prevention | Primary key claims in identity store, before calls; SQL persistence, in-memory only per process as explicitly requested. |
| Partial results | Explicit truncation flag for paginated results. |
| Unknown outcomes | Preserve pending claim; look up by deterministic reference and never blindly resend. |
| Missing local records | Look up customer by stable application user reference before reporting none. |

### DUPLICATE CLAIMS

| Write | Where claim stored | What rejects second | Where rejection caught | Where in code |
| --- | --- | --- | --- | --- |
| Customer | Identity database | primary key | `SubscriptionBillingService.Claim` | `SubscriptionBillingService.Claim` → `SubscriptionBillingService.EnsureCustomer` (`CreateCustomer`, then `Complete`) |
| Subscription | Identity database | primary key | `SubscriptionBillingService.Claim` | `SubscriptionBillingService.Claim` → `SubscriptionBillingService.Subscribe` (`CreateSubscription`, then `Complete`) |

### PAGED READS

| Read | Cap | Caller signal | Where in code |
| --- | --- | --- | --- |
| Products | 100 pages | `PagedResult.Truncated` | `SubscriptionBillingService.Plans` |
| Subscriptions | 100 pages | `PagedResult.Truncated` | `SubscriptionBillingService.Mine` |

### UNKNOWN OUTCOMES

| Write | Re-read | Reference | Where in code | Connection-failure test |
| --- | --- | --- | --- | --- |
| Customer | `ReadCustomerByReference` | application user reference | `SubscriptionBillingService.EnsureCustomer` catch and subsequent calls | `SubscriptionRecoveryTests.LostWriteResponseIsReconciledWithoutSendingAgain`; `MissingReconciliationResultDoesNotRepeatAnUncertainWrite` |
| Subscription | `FindSubscription` | application user and plan reference | `SubscriptionBillingService.Subscribe` catch and subsequent calls | `SubscriptionRecoveryTests.LostWriteResponseIsReconciledWithoutSendingAgain` |

## 6. Assumptions & Blockers

One subscription per user and offered plan is the deduplication boundary; ambiguous claims remain pending until reconciliation can find a result. Existing SQL Server identity storage provides durable claims; the requested in-memory mode intentionally loses them on restart. SDK reference is local to the installed plugin; CI and teammates must install it and re-point the project reference.

## 7. Source labels

Paths above are relative to the plugin's `sdk/dotnet/` source. Provider visibility after an ambiguous write is UNVERIFIED; the conservative pending claim prevents a duplicate when lookup does not settle it.
