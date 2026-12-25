# Maxio integration plan

## 1. Scope and sequence

1. Configure the generated SDK and bind `Maxio` settings; use the sandbox site supplied by the operator.
2. Read site currency and invoicing mode with `ReadSite`; list the configured family with `ListProductsForProductFamily`; validate a selected handle against that list.
3. Claim the customer write in the identity database, reconcile by `ReadCustomerByReference`, then `CreateCustomer` if needed.
4. Claim the user/plan subscription write, reconcile with `FindSubscription`, then `CreateSubscription` if needed.
5. Read the shopper's provider data with `ListCustomerSubscriptions`; return the provider's state and price.
6. Exercise authentication, concurrency, failed writes, paging, and sandbox flows.

## 2. CONTRACT SHEET

Signatures are generated code, verbatim; each operation that takes input takes ONE request record as its first parameter, built with an object initializer using the record's own property names.
Every SDK type is fully qualified with the namespace its source path implies, not a neighboring type's namespace.

| Controller and signature | Request and body fields used | Response and errors | Pagination / source |
| --- | --- | --- | --- |
| `Sites.ReadSite(RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | No request record. | `MaxioAdvancedBilling.Models.SiteResponse.Site` required; `Site.Currency` string? (`currency`), `RelationshipInvoicingEnabled` bool? (`relationship_invoicing_enabled`). Case B `RawError`. | none; `sdk/dotnet/map/operations/Sites.md`, `Models/SiteResponse.cs`, `Models/Site.cs` |
| `ProductFamilies.ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: required string `ProductFamilyId` (handle prefixed `handle:`), int `Page`, int `PerPage`, bool? `IncludeArchived` | `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>`; required `Product` (`product`); `Product`: `Id`, `Name`, `Handle`, `PriceInCents`, `Interval`, `IntervalUnit`, `ArchivedAt` (all nullable). Case A `ListProductsForProductFamilyError`: `TryGetString` 404, `TryGetRawError` fallback | Request documents page/200 max. `sdk/dotnet/map/operations/ProductFamilies.md`, `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`, `Models/ProductResponse.cs`, `Models/Product.cs` |
| `Customers.ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`: required string `Reference` | `MaxioAdvancedBilling.Models.CustomerResponse.Customer` required; `Customer.Id` int? and `Reference` string?. Case B `RawError` | none; `sdk/dotnet/map/operations/Customers.md`, `Models/CustomerResponse.cs`, `Models/Customer.cs` |
| `Customers.CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest.Body` optional `MaxioAdvancedBilling.Models.CreateCustomerRequest`; required `Customer` (`customer`): `CreateCustomer` required `FirstName` (`first_name`), `LastName` (`last_name`), `Email` (`email`); optional `Reference` (`reference`) | `CustomerResponse.Customer.Id`. Case A `CreateCustomerError`: `TryGetCustomerErrorResponseModel` 422, `TryGetRawError` fallback | none; `sdk/dotnet/map/operations/Customers.md`, `Models/CreateCustomerRequest.cs`, `Models/CreateCustomer.cs` |
| `Subscriptions.FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest.Reference` string? | `MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription` nullable; `Subscription.Id`, `Reference`, `Product`, `ProductPriceInCents`, `State`, `CurrentPeriodEndsAt`, `Currency`. Case A `FindSubscriptionError`: `TryGetNoContent` 404, `TryGetRawError` fallback | none; `sdk/dotnet/map/operations/Subscriptions.md`, `Models/SubscriptionResponse.cs`, `Models/Subscription.cs` |
| `Subscriptions.CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest.Body` optional `MaxioAdvancedBilling.Models.CreateSubscriptionRequest`; required `Subscription` (`subscription`): `CreateSubscription.ProductHandle` (`product_handle`), `CustomerId` (`customer_id`), `Reference` (`reference`), `PaymentCollectionMethod` (`payment_collection_method`) optional in model, product and customer required by docs. No payment profile supplied for no-card products. | `SubscriptionResponse.Subscription` nullable; fields as above. Case A `CreateSubscriptionError`: `TryGetErrorListResponseModel` 422, `TryGetRawError` fallback | none; `sdk/dotnet/map/operations/Subscriptions.md`, `Models/CreateSubscriptionRequest.cs`, `Models/CreateSubscription.cs` |
| `Customers.ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest.CustomerId`: required int | `IReadOnlyList<SubscriptionResponse>` as above. Case B `RawError` | none; `sdk/dotnet/map/operations/Customers.md`, `Requests/Customers/ListCustomerSubscriptionsRequest.cs` |

Enums exposed as their wire values: `IntervalUnit.Day` = day, `.Month` = month; `SubscriptionState` includes pending, failed_to_create, trialing, assessing, active, soft_failure, past_due, suspended, canceled, expired, paused, unpaid, trial_ended, on_hold, awaiting_signup. Sources: `sdk/dotnet/src/MaxioAdvancedBilling/Models/Enums/IntervalUnit.cs`, `SubscriptionState.cs`.

`CollectionMethod`: `Automatic` = automatic, `Remittance` = remittance, `Prepaid` = prepaid, `Invoice` = invoice. The SDK describes remittance, automatic, and prepaid for Relationship Invoicing and invoice and automatic for legacy statements. Source `sdk/dotnet/src/MaxioAdvancedBilling/Models/Enums/CollectionMethod.cs`. The integration selects remittance or invoice from `ReadSite` for the requested no-card signup; an unknown mode fails safely.

Client: `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBillingClientOptions)`, BasicAuth username is API key and password `x`. `ServerEnvironment.Us` is the default. Production group is `https://{site}.chargify.com` (US), `https://{site}.ebilling.maxio.com` (EU); Ebb group is `https://events.chargify.com/{site}` in both. This scope uses Production only. There is no sandbox enum; the operator supplies the sandbox site. `Maxio:BaseUrl` overrides the Production US base URL. Source `sdk/dotnet/sdk-map.md`.

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Subscription product handle must occur in configured family's available products | `CreateSubscription` ← `ListProductsForProductFamily` | subscription service validates the handle against the full family list before writing |
| Subscription customer ID must be the caller's claimed customer | `CreateSubscription` ← `ReadCustomerByReference` / `CreateCustomer` | subscription service takes ID only from the customer's provider result |

## 3. Trap notes

* Client lifetime and DNS affect availability. MUST load maxio-advanced-billing:dotnet-client-initialization
* Missing credentials defer failure to requests. MUST load maxio-advanced-billing:dotnet-authentication
* Request envelopes and response wrappers affect every call. MUST load maxio-advanced-billing:dotnet-calling-endpoints
* Open enums and nullable fields affect response mapping. MUST load maxio-advanced-billing:dotnet-models
* Error and deserialization boundaries determine safe outcomes. MUST load maxio-advanced-billing:dotnet-error-handling
* Retry semantics, base URL and paging affect correctness. MUST load maxio-advanced-billing:dotnet-configuration-resilience
* Testing transport faults requires a real SDK transport seam. MUST load maxio-advanced-billing:dotnet-testing

## 4. REQUIRED READING

* maxio-advanced-billing:dotnet-client-initialization — client setup
* maxio-advanced-billing:dotnet-authentication — credentials
* maxio-advanced-billing:dotnet-calling-endpoints — calls
* maxio-advanced-billing:dotnet-models — models
* maxio-advanced-billing:dotnet-error-handling — error boundary
* maxio-advanced-billing:dotnet-configuration-resilience — resilience and paging
* maxio-advanced-billing:dotnet-testing — tests

A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| Concern | Decision |
| --- | --- |
| Credential fail-fast | Bind and validate `Maxio:ApiKey`, `Maxio:Subdomain` (unless override), `Maxio:ProductFamilyHandle` at host startup. |
| Secret sourcing and rotation | IConfiguration / user-secrets or deployment secret store; singleton client captures options on construction; rotation requires restart. |
| Total timeout budget | Disable retries; a 30-second request deadline plus up to 10 seconds of independent write reconciliation. Each provider attempt has a 10-second timeout. |
| Write-retry ownership | SDK retries disabled for both writes. |
| Idempotency and ambiguous writes | No request-record key on either write. Persist claims before calls; reconcile by application reference. Never resend an unresolved ambiguous call. |
| Observability | Log failure class and safe status, not bodies or credentials. Provider correlation ID is not defined by the scoped error models. |
| Sensitive data | Customer creation contains personal information; request-body logging off and explicit logger factory; no form body in scope. |
| Environment selection | Production group US sandbox site; no sandbox enum. Ebb unused. `Maxio:BaseUrl` overrides the selected Production base URL. |
| Duplicate prevention | Primary-key claims in existing identity store before each write; see table below. |
| Partial results | Family list returns a truncation indication; deny subscription when offer list is incomplete. Customer-subscription operation has no paging inputs. |
| Unknown outcomes | Retain uncertain claims and repeatedly reconcile by reference; do not repeat unresolved writes. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| CreateCustomer | Identity database | primary key | `SubscriptionService.Claim` catches the failed save | `SubscriptionService.Claim`, `SubscriptionService.EnsureCustomer` |
| CreateSubscription | Identity database | primary key | `SubscriptionService.Claim` catches the failed save | `SubscriptionService.Claim`, `SubscriptionService.Subscribe` |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| ListProductsForProductFamily | 100 pages of 200 | response `truncated`, write is refused | `SubscriptionService.Plans` |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| CreateCustomer | ReadCustomerByReference | durable customer claim reference | `SubscriptionService.EnsureCustomer` catch and `FindCustomer`; repeated requests also reconcile | `SubscriptionServiceTests.LostWriteResponsesAreReconciledWithoutRepeatingWrites` |
| CreateSubscription | FindSubscription | durable subscription claim reference | `SubscriptionService.Subscribe` catch and `FindSubscription`; repeated requests also reconcile | `SubscriptionServiceTests.LostWriteResponsesAreReconciledWithoutRepeatingWrites` |

## 6. Assumptions and blockers

* Each shopper may create one subscription per offered product. An ambiguous write stays pending until found, because a negative lookup cannot prove the write will never arrive.
* The existing in-memory store is for development only and loses claims on restart; SQL Server deployments must migrate the identity database before serving traffic.
* `ListCustomerSubscriptions` has no paging controls in this SDK; completeness beyond the provider's contract is UNVERIFIED.

## 7. Source labels

All SDK paths above are relative to the plugin root. `UNVERIFIED` identifies facts only live traffic can settle.
