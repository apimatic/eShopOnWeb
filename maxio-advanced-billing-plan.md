# Maxio Advanced Billing integration plan

## 1. Scope & sequence
1. Resolve configured family handle and list offered plans using `ProductFamilies.ListProductsForProductFamily`.
2. Resolve JWT identity through Identity; claim customer creation, `Customers.ReadCustomerByReference` then `Customers.CreateCustomer` if absent.
3. Claim enrollment, validate handle against offered plans, reconcile with `Subscriptions.FindSubscription`, then `Subscriptions.CreateSubscription`.
4. Read `Customers.ListCustomerSubscriptions` using customer reference; verify with sandbox and HTTP-seam tests.

## 2. CONTRACT SHEET
Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

| Controller / verbatim signature | Request members and body fields used | Response / errors / paging | Source |
| --- | --- | --- | --- |
| `ProductFamilies.ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: `ProductFamilyId: string` required (handle prefixed `handle:`), `Page: int`, `PerPage: int`, `IncludeArchived: bool?` | `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>` → required `Product` → nullable `Id`, `Handle`, `Name`, `PriceInCents`, `Interval`, `IntervalUnit`, `ArchivedAt`. A: `ListProductsForProductFamilyError.TryGetString` 404; raw fallback. Pages 1.., up to 200/page. | `sdk/dotnet/map/operations/ProductFamilies.md`; `sdk/dotnet/src/MaxioAdvancedBilling/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `sdk/dotnet/src/MaxioAdvancedBilling/Models/Product.cs` |
| `Customers.ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`: required `Reference: string` | `MaxioAdvancedBilling.Models.CustomerResponse.Customer` required; `Customer.Id: int?`. B: `RawError`. No paging. | `sdk/dotnet/map/operations/Customers.md`; `sdk/dotnet/src/MaxioAdvancedBilling/Models/Customer.cs` |
| `Customers.CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest.Body: CreateCustomerRequest?`; `MaxioAdvancedBilling.Models.CreateCustomerRequest.Customer (customer): CreateCustomer` required; `CreateCustomer.FirstName (first_name), LastName (last_name), Email (email): string` required, `Reference (reference): string?`. Other optional fields omitted. | `CustomerResponse.Customer.Id`; A: `CreateCustomerError.TryGetCustomerErrorResponseModel` 422, raw fallback; no paging. No request idempotency key. | `sdk/dotnet/map/operations/Customers.md`; `sdk/dotnet/src/MaxioAdvancedBilling/Models/CreateCustomer.cs` |
| `Customers.ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest.CustomerId: int` required | `IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>` → optional `Subscription` → `Id`, `State`, `Product`, `ProductPriceInCents`, `CurrentPeriodEndsAt`, `NextAssessmentAt`, `Currency`, `Reference`. B: `RawError`. No paging parameters. | `sdk/dotnet/map/operations/Customers.md`; `sdk/dotnet/src/MaxioAdvancedBilling/Models/Subscription.cs` |
| `Subscriptions.FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest.Reference: string?` | `SubscriptionResponse.Subscription` as above; A: `FindSubscriptionError.TryGetNoContent` 404, raw fallback. No paging. | `sdk/dotnet/map/operations/Subscriptions.md`; `sdk/dotnet/src/MaxioAdvancedBilling/Requests/Subscriptions/FindSubscriptionRequest.cs` |
| `Subscriptions.CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest.Body: CreateSubscriptionRequest?`; `MaxioAdvancedBilling.Models.CreateSubscriptionRequest.Subscription (subscription): CreateSubscription` required; `CreateSubscription.ProductHandle (product_handle): string?`, `CustomerId (customer_id): int?`, `Reference (reference): string?`, `PaymentCollectionMethod (payment_collection_method): CollectionMethod?`. Product handle or id and customer id or reference/attributes required by docs; all other optional fields omitted. | `SubscriptionResponse.Subscription`; A: `CreateSubscriptionError.TryGetErrorListResponseModel` 422, raw fallback. No paging. No request idempotency key. | `sdk/dotnet/map/operations/Subscriptions.md`; `sdk/dotnet/src/MaxioAdvancedBilling/Models/CreateSubscription.cs` |

`MaxioAdvancedBilling.Models.Enums.IntervalUnit`: day, month; `SubscriptionState`: pending, failed_to_create, trialing, assessing, active, soft_failure, past_due, suspended, canceled, expired, paused, unpaid, trial_ended, on_hold, awaiting_signup; unknown string values possible. Source: respective `sdk/dotnet/src/MaxioAdvancedBilling/Models/Enums/` files.
Client: `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBillingClientOptions)`, Basic username API key and password `x`, `ServerEnvironment.Us`; Production US `https://{site}.chargify.com`, EU `https://{site}.ebilling.maxio.com`; Ebb US/EU `https://events.chargify.com/{site}`. Scope uses Production only. Source: `sdk/dotnet/sdk-map.md`, `dotnet-authentication`.

`MaxioAdvancedBilling.Models.Enums.CollectionMethod`: automatic, remittance, prepaid, invoice. Source: `sdk/dotnet/src/MaxioAdvancedBilling/Models/Enums/CollectionMethod.cs`. The sandbox rejected automatic collection without a payment method; `SubscriptionBillingService.Subscribe` uses remittance for the no-card flow, verified in the sandbox.

### CROSS-OPERATION INVARIANTS
| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Requested plan must belong to configured family's offered active plan set | `CreateSubscription` ← `ListProductsForProductFamily` | enrollment service before the provider write |
| Customer id used for enrollment must come from resolved caller's reference | `CreateSubscription` ← `ReadCustomerByReference` / `CreateCustomer` | enrollment service before the provider write |

## 3. Trap notes
- Configure transport and client lifetime correctly or DNS/timeout behavior is unsafe. MUST load maxio-advanced-billing:dotnet-client-initialization
- Validate credential source before accepting traffic. MUST load maxio-advanced-billing:dotnet-authentication
- Request records and envelopes differ from flat SDK calls. MUST load maxio-advanced-billing:dotnet-calling-endpoints
- Open enums and nullable envelopes require handling. MUST load maxio-advanced-billing:dotnet-models
- Typed and untyped failures have different surfaces. MUST load maxio-advanced-billing:dotnet-error-handling
- Retry, timeout, paging and logging defaults may cause duplicate writes, incomplete results or sensitive output. MUST load maxio-advanced-billing:dotnet-configuration-resilience
- Network-loss reconciliation needs tests at the SDK transport seam. MUST load maxio-advanced-billing:dotnet-testing

## 4. REQUIRED READING
- maxio-advanced-billing:dotnet-client-initialization — client/DI
- maxio-advanced-billing:dotnet-authentication — credentials
- maxio-advanced-billing:dotnet-calling-endpoints — operations
- maxio-advanced-billing:dotnet-models — models
- maxio-advanced-billing:dotnet-error-handling — errors
- maxio-advanced-billing:dotnet-configuration-resilience — resilience
- maxio-advanced-billing:dotnet-testing — tests

A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS
| Concern | Decision |
| --- | --- |
| Credential fail-fast | Validate `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle` at startup; password fixed by SDK auth contract. |
| Secret sourcing & rotation | Configuration/user-secrets; singleton captures settings at first resolution, restart for rotation. |
| Total timeout budget | 5-second attempt, one read retry, bounded caller cancellation budget 15 seconds per SDK read and complete plan listing; writes one 5-second attempt. |
| Retry | Read one retry; write calls `MaxRetries = 0`. |
| Idempotency & ambiguous writes | No request keys. Persistent primary-key claims before customer and subscription writes. Reconcile through provider references; retain unknown claim rather than resending. |
| Observability | Log failure category and status at warning, never payload or credentials. The error models used here do not declare a provider correlation identifier. |
| Sensitive data | Customer request carries email and name. Explicit logger factory; request body logging off, no sensitive form fields sent. |
| Environment | US Production group uses configured sandbox site or `Maxio:BaseUrl` override; SDK has no separate sandbox enum. Ebb group unused. |
| Duplicate prevention | Database primary-key claims on customer per user and enrollment per user+plan; SQL Server persists, in-memory per-run only. |
| Partial results | `truncated` boolean when plan pagination cap reached; reject writes when offer list incomplete. |
| Unknown outcomes | On connection/timeout/ambiguous errors retain claim and use reference lookups; subsequent reconciliation never re-sends unresolved write. |
| Missing local records | Read customer by app reference before reporting no subscriptions; find subscription by reference before creating. |

### DUPLICATE CLAIMS
| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| CreateCustomer | Identity database primary-key claim | Database duplicate primary key | `SubscriptionBillingService.Claim` catches `DbUpdateException` / `ArgumentException` | `SubscriptionBillingService.Claim` → `SubscriptionBillingService.EnsureCustomer` |
| CreateSubscription | Identity database primary-key claim | Database duplicate primary key | `SubscriptionBillingService.Claim` catches `DbUpdateException` / `ArgumentException` | `SubscriptionBillingService.Claim` → `SubscriptionBillingService.Subscribe` |

### PAGED READS
| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| ListProductsForProductFamily | 20 pages of 200 | `truncated` response flag; writes rejected on truncation | `SubscriptionBillingService.ListPlans` |

### UNKNOWN OUTCOMES
| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| CreateCustomer | ReadCustomerByReference | stable user reference | `SubscriptionBillingService.EnsureCustomer` catch and subsequent calls | `SubscriptionBillingTests.ReconcilesLostWriteResponsesWithoutResending` |
| CreateSubscription | FindSubscription | stable user+plan reference | `SubscriptionBillingService.Subscribe` catch and subsequent calls | `SubscriptionBillingTests.ReconcilesLostWriteResponsesWithoutResending` |

## 6. Assumptions & Blockers
- The supplied site is the sandbox as stated by the user. The SDK has no sandbox environment selector.
- Existing in-memory Identity resets IDs across restarts and is only a local demo; production requires the existing persistent SQL Server provider and schema migration.
- `JwtSigningKey.Resolve` requires a configured secret outside development. JWTs now contain the user ID; `SubscriptionEndpoints.CurrentUser` also supports existing name-only tokens.

## 7. Source labels
Paths above are relative to plugin root. `UNVERIFIED` marks live-wire-dependent behavior.
