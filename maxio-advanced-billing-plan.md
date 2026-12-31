# Maxio Advanced Billing integration plan

## 1. Scope & sequence

1. Configure the SDK and durable Identity database claims; authenticate the caller through the existing JWT identity.
2. Offer plans with `ProductFamilies.ListProductsForProductFamily`.
3. Claim customer creation; `Customers.ReadCustomerByReference`, then `Customers.CreateCustomer` if absent.
4. Claim subscription creation; reconcile with `Subscriptions.FindSubscription`, then `Subscriptions.CreateSubscription` if no claim exists.
5. Read current provider state with `Customers.ReadCustomerByReference` and `Subscriptions.ListSubscriptions`.
6. Test claims, uncertain writes, authorization, live sandbox flow, and build.

## 2. CONTRACT SHEET

Signatures are generated code, verbatim: each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

| Controller · signature | Request and body | Response fields | Error and pagination | Source |
| --- | --- | --- | --- | --- |
| `ProductFamilies.ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Requests.ProductFamilies.ListProductsForProductFamilyRequest`: required `ProductFamilyId:string` (ID or `handle:` prefixed handle), `Page:int=1`, `PerPage:int=20`, `IncludeArchived:bool?`; no body | `IReadOnlyList<Models.ProductResponse>`; `Product` required, `Product.Id`, `Name`, `Handle`, `PriceInCents`, `Interval`, `IntervalUnit`, `ArchivedAt`, `RequireCreditCard` nullable | A `ListProductsForProductFamilyError`, `TryGetString` 404, `TryGetRawError`; page manually, up to 200/page | `map/operations/ProductFamilies.md`; `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `Models/ProductResponse.cs`; `Models/Product.cs` |
| `Customers.ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Requests.Customers.ReadCustomerByReferenceRequest.Reference:string` required; no body | `Models.CustomerResponse.Customer` required; `Customer.Id:int?`, `Reference:string?` | B `RawError`; no pagination | `map/operations/Customers.md`; `Models/CustomerResponse.cs`; `Models/Customer.cs` |
| `Customers.CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Requests.Customers.CreateCustomerOperationRequest.Body:Models.CreateCustomerRequest?`; body `Customer (customer):Models.CreateCustomer` required with `FirstName (first_name):string`, `LastName (last_name):string`, `Email (email):string` required and `Reference (reference):string?`; no request idempotency key | `Models.CustomerResponse.Customer.Id:int?` | A `CreateCustomerError`, `TryGetCustomerErrorResponseModel` 422, `TryGetRawError`; no pagination | `map/operations/Customers.md`; `Models/CreateCustomerRequest.cs`; `Models/CreateCustomer.cs` |
| `Subscriptions.FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Requests.Subscriptions.FindSubscriptionRequest.Reference:string?`; no body | `Models.SubscriptionResponse.Subscription:Models.Subscription?`, fields below | A `FindSubscriptionError`, `TryGetNoContent` 404, `TryGetRawError`; no pagination | `map/operations/Subscriptions.md`; `Models/SubscriptionResponse.cs`; `Models/Subscription.cs` |
| `Subscriptions.CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Requests.Subscriptions.CreateSubscriptionOperationRequest.Body:Models.CreateSubscriptionRequest?`; required `Subscription (subscription):Models.CreateSubscription`; `ProductHandle (product_handle):string?`, `CustomerId (customer_id):int?`, `Reference (reference):string?`, `PaymentCollectionMethod (payment_collection_method):Models.Enums.CollectionMethod?`; operation docs require product handle or ID and existing customer ID/reference or attributes. Omit card, price point, coupons and other optional properties. No request idempotency key. | `SubscriptionResponse.Subscription`: `Id:int?`, `Product:Product?`, `State:SubscriptionState?`, `ProductPriceInCents:long?`, `CurrentPeriodEndsAt:DateTimeOffset?`, `NextAssessmentAt:DateTimeOffset?`, `Currency:string?`, `Reference:string?`, `Customer:Customer?` | A `CreateSubscriptionError`, `TryGetErrorListResponseModel` 422, `TryGetRawError`; no pagination | `map/operations/Subscriptions.md`; `Api/Subscriptions.cs`; `Models/CreateSubscriptionRequest.cs`; `Models/CreateSubscription.cs`; `Models/Subscription.cs` |
| `Subscriptions.ListSubscriptions(ListSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Requests.Subscriptions.ListSubscriptionsRequest.CustomerId:int?`, `Page:int=1`, `PerPage:int=20`; no body | `IReadOnlyList<SubscriptionResponse>`; fields as above | B `RawError`; page manually, max 200/page | `map/operations/Subscriptions.md`; `Requests/Subscriptions/ListSubscriptionsRequest.cs` |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Submitted handle belongs to configured family and is offered | `CreateSubscription` ← `ListProductsForProductFamily` | subscription service checks full offered list before claim/write |
| Submitted customer ID belongs to authenticated user's reference | `CreateSubscription` ← `ReadCustomerByReference` / `CreateCustomer` | subscription service uses only resolved provider customer ID |

Enums returned unchanged: `Models.Enums.IntervalUnit` day/month, `Models.Enums.SubscriptionState` open enum; emit `.Value`. `Models.Enums.CollectionMethod.Remittance` uses remittance for the card-free flow; the sandbox rejected automatic collection because no payment method was on file. Source: `Models/Enums/CollectionMethod.cs`, `Models/CreateSubscription.cs`. Client: `MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBillingClientOptions)`; Basic username is API key, password `x`; production group US subdomain or explicit base override. No SDK sandbox enum.

## 3. Trap notes

| Step | Hazard |
| --- | --- |
| Client | Long-lived client's handler rotation and logging defaults; **MUST load maxio-advanced-billing:dotnet-client-initialization** |
| Auth | Credential validation and construction timing; **MUST load maxio-advanced-billing:dotnet-authentication** |
| Reads/writes | Request record/envelope and write retries; **MUST load maxio-advanced-billing:dotnet-calling-endpoints** |
| Models | Open enums and nullable envelopes; **MUST load maxio-advanced-billing:dotnet-models** |
| Boundary | Typed and malformed error bodies; **MUST load maxio-advanced-billing:dotnet-error-handling** |
| Resilience | Per-attempt timeout, paging, sensitive bodies and base override; **MUST load maxio-advanced-billing:dotnet-configuration-resilience** |
| Tests | Failure after a write and SDK transport seam; **MUST load maxio-advanced-billing:dotnet-testing** |

## 4. REQUIRED READING

- maxio-advanced-billing:dotnet-client-initialization · client
- maxio-advanced-billing:dotnet-authentication · credentials
- maxio-advanced-billing:dotnet-calling-endpoints · operations
- maxio-advanced-billing:dotnet-models · models
- maxio-advanced-billing:dotnet-error-handling · boundary
- maxio-advanced-billing:dotnet-configuration-resilience · timeout, paging, logging
- maxio-advanced-billing:dotnet-testing · tests

A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| Concern | Decision |
| --- | --- |
| Credential fail-fast | Bind `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, `Maxio:BaseUrl`; refuse missing key/family and missing subdomain when no override. |
| Secret rotation | User-secrets/configuration; SDK singleton captures settings once, restart after rotation. |
| Total timeout budget | 5 seconds/attempt, 1 read retry and 1 second backoff plus jitter; enforce 15 seconds per provider call via cancellation. |
| Retries | One retry for reads; `MaxRetries=0` for each write. |
| Idempotency and ambiguous writes | Neither write exposes a request key; local primary-key claim precedes each write. Stable provider references enable reconciliation. Never resend an ambiguous claim automatically. |
| Observability | Log safe status and the local HTTP trace ID; the provider error models in scope do not declare a correlation ID. Never log response bodies. |
| Sensitive data | Customer request carries personal data; explicitly set logger factory, disable request-body logging, do not log personal data. No form requests. |
| Environment | US and EU environments; Production and Ebb groups. Scope uses Production US only; sandbox site supplied in configuration; optional override honored verbatim. No SDK sandbox member. |
| Duplicate prevention | Durable SQL primary-key claims, or in-memory primary-key for this demonstration run; see duplicate claims. |
| Partial results | Paged list returns `truncated`; reject enrollment validation when offered list truncated. |
| Unknown outcomes | Re-read by stable reference; retain unresolved claim if provider lookup is inconclusive. |
| Missing local records | Lookup provider by user reference before returning none or creating customer; reconcile subscription by reference before creating. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| CreateCustomer | Identity DB primary-key claim | Duplicate primary key | `SubscriptionBillingService.Claim` save conflict catch | `SubscriptionBillingService.Claim` → `SubscriptionBillingService.EnsureCustomer` (`CreateCustomer`) |
| CreateSubscription | Identity DB primary-key claim per user and plan | Duplicate primary key | `SubscriptionBillingService.Claim` save conflict catch | `SubscriptionBillingService.Claim` → `SubscriptionBillingService.Subscribe` (`CreateSubscription`) |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| ListProductsForProductFamily | 100 pages | `truncated` response flag; enrollment fails closed | `SubscriptionBillingService.Plans` |
| ListSubscriptions | 100 pages | `truncated` response flag | `SubscriptionBillingService.Mine` |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| CreateCustomer | ReadCustomerByReference | stable application user reference | `SubscriptionBillingService.EnsureCustomer` catch; claim remains if lookup cannot settle | `SubscriptionBillingTests.ReconcilesBothWritesWhenTheConnectionFailsAfterProviderAcceptsThem` |
| CreateSubscription | FindSubscription | stable application user and plan reference | `SubscriptionBillingService.Subscribe` catch; claim remains if lookup cannot settle | `SubscriptionBillingTests.ReconcilesBothWritesWhenTheConnectionFailsAfterProviderAcceptsThem` |

## 6. Assumptions & Blockers

- User identity IDs are persistent when SQL is used; in-memory seeding creates new IDs on restart and cannot provide cross-restart duplicate protection.
- A customer may hold one subscription per offered plan through this API; repeat requests resolve to that subscription. Re-enrollment after cancellation requires a separate lifecycle design.
- Provider reference read-after-write timing is UNVERIFIED. Keep the claim indefinitely if the write outcome cannot be established; do not assume a 404 proves no write happened.
- Existing JWT key is hard-coded in the reference app. Secure configuration is necessary before using it to authorize billing.

## 7. Source labels

SDK paths are relative to the plugin's `sdk/dotnet/`; `UNVERIFIED` means live traffic is required.
