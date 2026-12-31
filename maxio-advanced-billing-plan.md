# Maxio Advanced Billing integration plan

## 1. Scope & sequence

1. Configure the SDK and persistent claims in the existing identity database.
2. Offer configured-family products with `ListProductsForProductFamily`.
3. Resolve/create customers with `ReadCustomerByReference` and `CreateCustomer`.
4. Claim and create subscriptions with `FindSubscription` and `CreateSubscription`; reconcile ambiguous outcomes by reference.
5. Read account subscriptions from `ListCustomerSubscriptions`; exercise authenticated HTTP flows.

## 2. CONTRACT SHEET

Signatures are generated code, verbatim — each operation with inputs takes ONE request record, initialized by its own properties, never flat arguments.
Every SDK type is fully qualified by the namespace implied by its own source path.

| Controller and operation | Request and body | Response and errors | Source |
| --- | --- | --- | --- |
| `ProductFamilies.ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: required `ProductFamilyId: string` (handle prefixed `handle:`); `Page: int`, `PerPage: int`, optional `IncludeArchived: bool?` | `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>`; `Product` required, `Handle`, `Name`, `PriceInCents`, `Interval`, `IntervalUnit`, `ArchivedAt` optional; Case A `ListProductsForProductFamilyError.TryGetString` (404), `TryGetRawError` | `sdk/dotnet/map/operations/ProductFamilies.md`; `sdk/dotnet/src/MaxioAdvancedBilling/Models/Product.cs` |
| `Customers.ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`: required `Reference: string` | `MaxioAdvancedBilling.Models.CustomerResponse.Customer` and `Id`; Case B `RawError` | `sdk/dotnet/map/operations/Customers.md` |
| `Customers.CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest.Body: CreateCustomerRequest?`; body `customer` required, `first_name`, `last_name`, `email` required strings; `reference` optional string, supplied for lookup | `CustomerResponse.Customer.Id`; Case A `CreateCustomerError.TryGetCustomerErrorResponseModel` (422), `TryGetRawError` | `sdk/dotnet/map/operations/Customers.md`; `sdk/dotnet/src/MaxioAdvancedBilling/Models/CreateCustomer.cs` |
| `Subscriptions.CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest.Body: CreateSubscriptionRequest?`; body `subscription` required, `product_handle`, `customer_id`, `reference`, `payment_collection_method` optional but supplied; no request idempotency member | `SubscriptionResponse.Subscription`: `id`, `state`, `product`, `product_price_in_cents`, `current_period_ends_at`, `currency`, `reference`; Case A `CreateSubscriptionError.TryGetErrorListResponseModel` (422), `TryGetRawError` | `sdk/dotnet/map/operations/Subscriptions.md`; `sdk/dotnet/src/MaxioAdvancedBilling/Models/CreateSubscription.cs`; `sdk/dotnet/src/MaxioAdvancedBilling/Models/Subscription.cs` |
| `Subscriptions.FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest.Reference: string?`, supplied | `SubscriptionResponse.Subscription`; Case A `FindSubscriptionError.TryGetNoContent` (404), `TryGetRawError` | `sdk/dotnet/map/operations/Subscriptions.md` |
| `Customers.ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest.CustomerId: int` required | `IReadOnlyList<SubscriptionResponse>`; Case B `RawError`; no pagination fields | `sdk/dotnet/map/operations/Customers.md` |

Client: `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBillingClientOptions)`; `BasicAuthCredentials.Username` is API key, password `x`; `ServerEnvironment.Us`; `Server.Production.Us.Site` or `BaseUrl`. `CollectionMethod.Remittance` maps to `remittance` for invoice collection (source `sdk/dotnet/src/MaxioAdvancedBilling/Models/Enums/CollectionMethod.cs`). Other optional request fields are omitted.

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Requested plan must be offered by the configured family | `CreateSubscription` ← `ListProductsForProductFamily` | enrollment service before the create call |
| Customer ID belongs to authenticated user | `CreateSubscription` ← `ReadCustomerByReference` / `CreateCustomer` | enrollment service before the create call |

## 3. Trap notes

- Client lifetime and connection rotation affect deployment resilience. **MUST load maxio-advanced-billing:dotnet-client-initialization**
- Credential validation and rotation affect startup. **MUST load maxio-advanced-billing:dotnet-authentication**
- Generated calls and request envelopes affect acceptance. **MUST load maxio-advanced-billing:dotnet-calling-endpoints**
- Open enums and response envelopes affect serialization. **MUST load maxio-advanced-billing:dotnet-models**
- Errors and unreadable bodies affect outcome certainty. **MUST load maxio-advanced-billing:dotnet-error-handling**
- Retries, deadlines, server overrides, logging and pagination affect correctness. **MUST load maxio-advanced-billing:dotnet-configuration-resilience**
- Failure injection requires the SDK HTTP seam. **MUST load maxio-advanced-billing:dotnet-testing**

## 4. REQUIRED READING

- maxio-advanced-billing:dotnet-client-initialization · client and DI
- maxio-advanced-billing:dotnet-authentication · credentials
- maxio-advanced-billing:dotnet-calling-endpoints · calls
- maxio-advanced-billing:dotnet-models · models
- maxio-advanced-billing:dotnet-error-handling · error boundary
- maxio-advanced-billing:dotnet-configuration-resilience · resilience
- maxio-advanced-billing:dotnet-testing · tests

A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| Concern | Decision |
| --- | --- |
| Credentials | Bind `Maxio` through configuration, fail startup on missing key, family or subdomain unless base override is supplied. |
| Secret rotation | User secrets/environment configuration; singleton captures configuration on first resolution, restart to rotate. |
| Timeout | 5-second attempt and one read retry, with a 30-second endpoint deadline for reads; each write and its immediate recovery have independent 15-second deadlines so client disconnects cannot interrupt reconciliation. |
| Retries | One read retry; zero write retries. |
| Idempotency | Neither write has a request idempotency key. Store claims before writes; use references for reconciliation. Customer reference uniqueness is documented. |
| Observability | Log safe operation and status at warning on failures; never bodies or secrets. |
| Sensitive data | Customer names and email are sensitive; disable body logging and explicitly supply logger factory. No sensitive form bodies in this scope. |
| Environment | Production and Ebb groups have Us/Eu environments; scope uses Production only. SDK has no sandbox enum: configure sandbox site/subdomain or override explicitly. |
| Concurrency | Durable identity database primary-key claims; in-memory mode lasts only for the process as specified in task. |
| Partial results | Products are paged and capped; expose truncation to caller and reject enrollment when incomplete. Customer subscriptions operation exposes no pagination. |
| Unknown outcomes | Persist unresolved claims and reconcile by reference; never blindly repeat ambiguous writes. |
| Missing records | Find provider customer by app-owned reference before returning an empty account. |

### DUPLICATE CLAIMS

| Write | Where claim is stored | What rejects second | Catch | Where in code |
| --- | --- | --- | --- | --- |
| Customer creation | Identity database claim PK | Duplicate key | `SubscriptionService.TryClaimAsync` | `SubscriptionService.TryClaimAsync` → `SubscriptionService.EnsureCustomerAsync` (`CreateCustomer`) |
| Subscription creation | Identity database claim PK | Duplicate key | `SubscriptionService.TryClaimAsync` | `SubscriptionService.TryClaimAsync` → `SubscriptionService.SubscribeAsync` (`CreateSubscription`) |

### PAGED READS

| Read | Cap | Caller indication | Where in code |
| --- | --- | --- | --- |
| Products for family | 100 pages of 200 | `truncated` response field | `SubscriptionService.PlansAsync` |

### UNKNOWN OUTCOMES

| Write | Re-read | Reference | Where in code | Test |
| --- | --- | --- | --- | --- |
| Customer | `ReadCustomerByReference` | app user reference | `SubscriptionService.EnsureCustomerAsync`; `BillingReconciler.ExecuteAsync` | `SubscriptionRecoveryTests.LostCustomerResponseIsReconciledBeforeSubscriptionIsCreated` |
| Subscription | `FindSubscription` | app user/plan reference | `SubscriptionService.SubscribeAsync`; `BillingReconciler.ExecuteAsync` | `SubscriptionRecoveryTests.LostSubscriptionResponseIsReconciledAndRepeatDoesNotWriteAgain`; `SubscriptionRecoveryTests.UnknownSubscriptionOutcomeRemainsClaimedAndIsNotResent` |

## 6. Assumptions & Blockers

- A user can hold one subscription per plan; a repeat enrollment returns the existing one.
- Unknown writes remain claimed until reconciled; absence on one lookup does not prove a write never landed. `BillingReconciler.ExecuteAsync` periodically rechecks them, and an unresolved claim needs investigation before manual reset.
- `SubscriptionService.Reference` scopes deterministic references to the configured site or base URL and authenticated user; `SubscriptionService.SubscribeAsync` permits one subscription per user and offered plan. `CollectionMethod.Remittance` selects invoice collection instead of immediate card collection.
- Sandbox data and references can change on re-seed. The app does not hard-code handles or numeric IDs.

## 7. Source labels

SDK references above are relative to the plugin root. Application persistence and API behavior are design decisions; live provider behavior is unverified until exercised.
