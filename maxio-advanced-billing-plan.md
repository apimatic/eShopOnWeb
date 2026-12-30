# Maxio Advanced Billing integration plan

## 1. Scope and sequence

| Step | Operations |
| --- | --- |
| Browse and validate offered products | ProductFamilies.ListProductsForProductFamily |
| Resolve or create customer | Customers.ReadCustomerByReference, Customers.CreateCustomer |
| Enroll and reconcile | Customers.ListCustomerSubscriptions, Subscriptions.CreateSubscription |
| Read account | Customers.ReadCustomerByReference, Customers.ListCustomerSubscriptions |

## 2. CONTRACT SHEET

Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

| Controller and signature | Request and body used | Response fields used | Error / paging | Source (under plugin `sdk/dotnet/`) |
| --- | --- | --- | --- | --- |
| `ProductFamilies.ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: required `ProductFamilyId: string` (handle prefixed `handle:`), `Page: int`, `PerPage: int` (max 200), `IncludeArchived: bool?` | `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>`; `Product` required; `Id (id): int?`, `Name (name): string?`, `Handle (handle): string?`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): IntervalUnit?`, `ArchivedAt (archived_at): DateTimeOffset?` | A: `ListProductsForProductFamilyError.TryGetString` 404, `TryGetRawError`; page/per_page | `map/operations/ProductFamilies.md`; `src/MaxioAdvancedBilling/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `src/MaxioAdvancedBilling/Models/Product.cs` |
| `Customers.ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest.Reference: string` required | `MaxioAdvancedBilling.Models.CustomerResponse.Customer` required; `Id (id): int?`, `Reference (reference): string?` | B: RawError; no paging | `map/operations/Customers.md`; `src/MaxioAdvancedBilling/Models/Customer.cs` |
| `Customers.CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest.Body: CreateCustomerRequest?`; `MaxioAdvancedBilling.Models.CreateCustomerRequest.Customer (customer): CreateCustomer` required; `CreateCustomer.FirstName (first_name): string`, `LastName (last_name): string`, `Email (email): string` required; `Reference (reference): string?` | `CustomerResponse.Customer.Id` | A: `CreateCustomerError.TryGetCustomerErrorResponseModel` 422, `TryGetRawError`; no key, no paging | `map/operations/Customers.md`; `src/MaxioAdvancedBilling/Models/CreateCustomer.cs` |
| `Customers.ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest.CustomerId: int` required | `IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>`; `Subscription (subscription): Subscription?`, `Id (id): int?`, `Reference (reference): string?`, `Product (product): Product?`, `State (state): SubscriptionState?`, `ProductPriceInCents (product_price_in_cents): long?`, `NextAssessmentAt (next_assessment_at): DateTimeOffset?`, `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?`, `Currency (currency): string?` | B: RawError; no paging specified; source says lists all | `map/operations/Customers.md`; `src/MaxioAdvancedBilling/Api/Customers.cs`; `src/MaxioAdvancedBilling/Models/Subscription.cs` |
| `Subscriptions.CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest.Body: CreateSubscriptionRequest?`; `MaxioAdvancedBilling.Models.CreateSubscriptionRequest.Subscription (subscription): CreateSubscription` required; `CreateSubscription.ProductHandle (product_handle): string?`, `CustomerId (customer_id): int?`, `Reference (reference): string?`; product handle or ID and customer ID, reference or attributes are required by field docs | `SubscriptionResponse.Subscription` and fields above | A: `CreateSubscriptionError.TryGetErrorListResponseModel` 422, `TryGetRawError`; no key, no paging | `map/operations/Subscriptions.md`; `src/MaxioAdvancedBilling/Models/CreateSubscription.cs` |

### CROSS-OPERATION INVARIANTS
| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Chosen product handle is in configured family's current non-archived offer | `CreateSubscription` ← `ListProductsForProductFamily` | subscription service before claim and provider write |
| Customer ID belongs to the authenticated user's reference | `CreateSubscription` ← `ReadCustomerByReference` / `CreateCustomer` | subscription service before provider write |

`MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance` sends `remittance`: the sandbox rejected automatic collection without a payment method. The client constructor is `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions)`; `BasicAuth.Username` is the API key and `Password` is `x`. `ServerEnvironment.Us` production server supports `Site` and `BaseUrl` overrides; only the Production server group is used (`sdk-map.md`, Servers & auth).

## 3. Trap notes
- Construction and lifetime can change credential and logging behavior. MUST load maxio-advanced-billing:dotnet-client-initialization
- Credential source precedence can silently override configuration. MUST load maxio-advanced-billing:dotnet-authentication
- Calls take request records and have different error cases. MUST load maxio-advanced-billing:dotnet-calling-endpoints
- Open enum and nullable envelope behavior requires explicit handling. MUST load maxio-advanced-billing:dotnet-models
- Provider errors can include malformed success and failure bodies. MUST load maxio-advanced-billing:dotnet-error-handling
- Attempt timeout, write retries, paging and log redaction affect correctness. MUST load maxio-advanced-billing:dotnet-configuration-resilience
- A failed transport after a write requires a realistic test seam. MUST load maxio-advanced-billing:dotnet-testing

## 4. REQUIRED READING
- maxio-advanced-billing:dotnet-client-initialization — client setup
- maxio-advanced-billing:dotnet-authentication — credentials
- maxio-advanced-billing:dotnet-calling-endpoints — calls
- maxio-advanced-billing:dotnet-models — models
- maxio-advanced-billing:dotnet-error-handling — errors
- maxio-advanced-billing:dotnet-configuration-resilience — retries, logging, pagination
- maxio-advanced-billing:dotnet-testing — tests

A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS
| Concern | Decision |
| --- | --- |
| Credential fail-fast | Bind `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, optional `Maxio:BaseUrl` from IConfiguration; validate nonblank required values at startup. |
| Secret sourcing & rotation | Development user-secrets, deployment configuration providers; singleton options captured at client resolution, rotation requires restart. |
| Total timeout budget | 20 seconds per API operation with cancellation including retry delays; 5-second attempts. |
| Retries | One retry for reads; no retries for writes via `RequestOptions.MaxRetries = 0`. |
| Idempotency & ambiguous writes | No request record has a real idempotency key. Claim first, reconcile customer by unique reference and subscription by customer list and app reference; never automatically resend unknown writes. |
| Observability | Log operation and HTTP status without bodies. The used error payloads do not declare a provider correlation ID. |
| Sensitive data | Customer email and name are personal data. Explicit logger factory, body/header logging off; form-body fields not used. |
| Environment selection | Production server group US/EU and Ebb US/EU are in map. Scope uses Production US only; site subdomain identifies sandbox, optional BaseUrl override. SDK has no sandbox enum. |
| Duplicate prevention | Durable database primary-key claims before both writes; in-memory database lasts one run only. |
| Partial results | Plans response reports `truncated` if page cap hit; writes reject incomplete offers. Customer subscriptions SDK operation has no pagination parameters. |
| Unknown outcomes | Keep pending claim and reconcile by provider reference in the failing call and on subsequent reads; do not retry ambiguous write. |
| Missing local records | Resolve customer at provider by application reference before returning empty. |

### DUPLICATE CLAIMS
| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| CreateCustomer | application database, customer claim by user ID | primary key | `SubscriptionService.Claim` | `SubscriptionService.Claim` → `SubscriptionService.EnsureCustomer` |
| CreateSubscription | application database, subscription claim by user ID and plan handle | primary key | `SubscriptionService.Claim` | `SubscriptionService.Claim` → `SubscriptionService.Subscribe` |

### PAGED READS
| Read | What caps it | How caller learns it was cut short | Where in the code |
| --- | --- | --- | --- |
| ListProductsForProductFamily | fixed page cap | `truncated` response field; reject subscribe | `SubscriptionService.Plans` |

### UNKNOWN OUTCOMES
| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| CreateCustomer | ReadCustomerByReference | app user reference | `SubscriptionService.EnsureCustomer` | `SubscriptionRecoveryTests.LostWriteResponsesAreReconciledWithoutSendingEitherWriteTwice` |
| CreateSubscription | ListCustomerSubscriptions | deterministic app subscription reference | `SubscriptionService.Subscribe` | `SubscriptionRecoveryTests.LostWriteResponsesAreReconciledWithoutSendingEitherWriteTwice` |

## 6. Assumptions & Blockers
- One subscription per user and plan; a repeated request resolves the original. A different plan is a separate enrollment.
- In-memory Identity IDs and claims are ephemeral across restarts, as specified by the task. Production requires a migrated durable SQL database shared by all API instances.
- Unknown writes remain pending if reconciliation does not find them, preventing a duplicate at the cost of manual recovery.

## 7. Source labels
Sources in the contract table are relative to the plugin's `sdk/dotnet/`; deployment and persistence choices above are application decisions.
