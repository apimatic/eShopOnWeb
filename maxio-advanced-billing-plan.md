# Maxio Advanced Billing — Subscribe

## 1. Scope & sequence

1. Reference the plugin project in place; bind and validate PublicApi configuration. Add EF write claims in the existing application database, not a second billing ledger.
2. Browse via `ListProducts`; reuse that same offer set for enrollment. No cart, order, catalog provisioning, usage or payment changes.
3. Resolve the authenticated shopper; `ReadCustomerByReference` → `CreateCustomer` only if absent. `ListCustomerSubscriptions` → `CreateSubscription` only if not already enrolled. Reconcile uncertain writes with those same reads.
4. Return live account details via `ReadCustomerByReference` → `ListCustomerSubscriptions`. Wire all three JWT endpoints, test concurrent/replayed writes and provider failures, then verify in sandbox.

## 2. CONTRACT SHEET

Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Below, method signatures use the generated short names verbatim. Qualify request records as `MaxioAdvancedBilling.Requests.<controller>.<record>`, `RequestOptions` as `MaxioAdvancedBilling.Core.RequestOptions`, models as `MaxioAdvancedBilling.Models.<type>`, enums as `MaxioAdvancedBilling.Models.Enums.<type>`, typed errors as `MaxioAdvancedBilling.Errors.<type>`. `?` optional, `!` required, `=` default. Each returns `Task<T>`; no automatic paging. A = `MaxioAdvancedBilling.Core.Exceptions.ApiException<TError>` plus `TryGetRawError(out RawError?)` fallback; B = same exception with `MaxioAdvancedBilling.Core.ErrorResponse.RawError` (StatusCode, ReadAsBytes/ReadAsString/ReadAsJson<T>). Sources relative to plugin `sdk/dotnet/`; named models are `src/MaxioAdvancedBilling/Models/<type>.cs`.

| Controller · method | Request members used | Body | T → projection below | Error | Pages | Source |
|---|---|---|---|---|---|---|
| Products · `ListProducts(ListProductsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | Page:int=1, PerPage:int=20 (max 200), IncludeArchived:bool? | — | `IReadOnlyList<ProductResponse>` → P | B | increment until a short page | map/operations/Products.md; Requests/Products/ListProductsRequest.cs |
| Customers · `ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | Reference:string! | — | `CustomerResponse` → C | B | — | map/operations/Customers.md; Api/Customers.cs |
| Customers · `CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | Body:CreateCustomerRequest? | Customer(customer):CreateCustomer! → FirstName(first_name), LastName(last_name), Email(email):string! each; Reference(reference):string? unique if supplied; always send. Omit address, locale and tax identifiers. | `CustomerResponse` → C | A CreateCustomerError: 422 TryGetCustomerErrorResponseModel(out CustomerErrorResponseModel?) | — | map/operations/Customers.md; Api/Customers.cs; Models/CreateCustomer.cs |
| Customers · `ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | CustomerId:int! | — | `IReadOnlyList<SubscriptionResponse>` → S | B | all for customer | map/operations/Customers.md; Api/Customers.cs |
| Subscriptions · `CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | Body:CreateSubscriptionRequest? | Subscription(subscription):CreateSubscription! → ProductHandle(product_handle):string?, CustomerId(customer_id):int?, Reference(reference):string?, PaymentCollectionMethod(payment_collection_method):CollectionMethod?; send all four (Remittance for invoice collection; sandbox rejected automatic without a card). Omit alternate product_id, customer_reference/customer_attributes, explicit price points, custom pricing, components and payment profiles. | `SubscriptionResponse` → S | A CreateSubscriptionError: 422 TryGetErrorListResponseModel(out ErrorListResponseModel?) | — | map/operations/Subscriptions.md; Api/Subscriptions.cs; Models/CreateSubscription.cs |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
|---|---|---|
| Requested handle must exactly match an offered, unarchived recurring product in the configured, unarchived family, without required card capture | CreateSubscription ← ListProducts | `SubscribeAsync` checks the same filtered plans as browse before either write; reject missing/ambiguous matches |
| Only the authenticated shopper's resolved customer ID is eligible | CreateSubscription, ListCustomerSubscriptions ← ReadCustomerByReference or CreateCustomer | `SubscribeAsync` and account read validate returned reference and ID; no customer selector from caller |

| Projection | Fields (wire): type | Source |
|---|---|---|
| P | ProductResponse.Product(product):Product! → Name(name), Handle(handle):string?; PriceInCents(price_in_cents):long?; Interval(interval):int?; IntervalUnit(interval_unit):IntervalUnit?; ArchivedAt(archived_at):DateTimeOffset?; RequireCreditCard(require_credit_card):bool?; ProductFamily(product_family):ProductFamily? → Handle(handle):string?, ArchivedAt(archived_at):DateTimeOffset? | Models/ProductResponse.cs, Product.cs, ProductFamily.cs |
| C | CustomerResponse.Customer(customer):Customer! → Id(id):int?, Reference(reference):string? | Models/CustomerResponse.cs, Customer.cs |
| S | SubscriptionResponse.Subscription(subscription):Subscription? → Id(id):int?, Reference(reference), Currency(currency):string?, Customer(customer):Customer? → C, Product(product):Product? → P (can be absent), State(state):SubscriptionState?, ProductPriceInCents(product_price_in_cents):long? (subscribed version, not current catalog price), NextAssessmentAt(next_assessment_at):DateTimeOffset? (next collection attempt, including retries) | Models/SubscriptionResponse.cs, Subscription.cs |
| Errors | CustomerErrorResponseModel.Errors(errors):MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse? (TryGetCustomerError / TryGetListOfString / TryGetUnknown); ErrorListResponseModel.Errors(errors):IReadOnlyList<string>!; never forward bodies | Models/CustomerErrorResponseModel.cs, AnyOf/ErrorsCustomerErrorResponse.cs, ErrorListResponseModel.cs |
| IntervalUnit | Day=day, Month=month | Models/Enums/IntervalUnit.cs |
| CollectionMethod | Automatic=automatic, Remittance=remittance, Prepaid=prepaid, Invoice=invoice | Models/Enums/CollectionMethod.cs |
| SubscriptionState | Pending=pending, FailedToCreate=failed_to_create, Trialing=trialing, Assessing=assessing, Active=active, SoftFailure=soft_failure, PastDue=past_due, Suspended=suspended, Canceled=canceled, Expired=expired, Paused=paused, Unpaid=unpaid, TrialEnded=trial_ended, OnHold=on_hold, AwaitingSignup=awaiting_signup. Preserve unknown wire values. | Models/Enums/SubscriptionState.cs |
| Client | `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient httpClient, MaxioAdvancedBillingClientOptions options)` or `AddMaxioAdvancedBillingClient`; `MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions.BasicAuth` = `MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials` with required Username from `Maxio:ApiKey`, Password fixed protocol literal `x`. `Server.Production.Us.Site` defaults to `subdomain`; replace with `Maxio:Subdomain` or set `Server.Production.Us.BaseUrl` verbatim from `Maxio:BaseUrl`. | sdk-map.md §§ Getting a client, Servers & auth |
| Missing customer | Treat only an explicit lookup 404 as absence; never infer absence from timeout, auth, malformed success or another error. | Sandbox verified: lookup of an unregistered shopper returned 404. |

## 3. Trap notes

- 1: SDK project portability can break CI. MUST load maxio-advanced-billing:dotnet-getting-started
- 1: Incorrect HTTP ownership or DI lifetime can exhaust connections. MUST load maxio-advanced-billing:dotnet-client-initialization
- 1: A blank credential can fail only when the first shopper arrives. MUST load maxio-advanced-billing:dotnet-authentication
- 1–3: Timeout scope, retry behavior, server selection and logging can cause duplicate writes or leaks. MUST load maxio-advanced-billing:dotnet-configuration-resilience
- 2–4: Misplaced call arguments can drop cancellation. MUST load maxio-advanced-billing:dotnet-calling-endpoints
- 2–4: Optional nested models and evolving enums can invalidate confirmations. MUST load maxio-advanced-billing:dotnet-models
- 3–4: Error-shape drift can bypass reconciliation. MUST load maxio-advanced-billing:dotnet-error-handling
- 4: Stubbing above transport can hide retry and serialization failures. MUST load maxio-advanced-billing:dotnet-testing

## 4. REQUIRED READING

| Skill | Step |
|---|---|
| maxio-advanced-billing:dotnet-getting-started | 1 reference and namespaces |
| maxio-advanced-billing:dotnet-client-initialization | 1 DI |
| maxio-advanced-billing:dotnet-authentication | 1 credentials |
| maxio-advanced-billing:dotnet-configuration-resilience | 1–3 server, limits, logging |
| maxio-advanced-billing:dotnet-calling-endpoints | 2–4 calls |
| maxio-advanced-billing:dotnet-models | 2–4 payloads |
| maxio-advanced-billing:dotnet-error-handling | 3–4 error boundary |
| maxio-advanced-billing:dotnet-testing | 4 verification |

Hazard: a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
|---|---|---|
| 1 | Credential fail-fast | PublicApi startup rejects blank `Maxio:ApiKey`, `Maxio:ProductFamilyHandle` or missing/blank `Maxio:Subdomain` without a valid absolute `Maxio:BaseUrl`. Protocol password constant. |
| 2 | Sourcing/rotation | IConfiguration Maxio section; environment-backed user secrets outside repo. Singleton options built once on first resolution; restart on rotation. |
| 3 | Total timeout | 30 s linked cancellation budget per endpoint across all calls including reconciliation, 10 s per attempt. Retain pending claim if no budget remains. |
| 4 | Write retries | Neither POST retried by SDK or application; no blind resend. |
| 5 | Idempotency | Neither request has a key. Claim before POST, save provider ID after, release definitive refusal, reconcile unknowns by stable references below. |
| 6 | Observability | Information on completion/replay; warning for upstream status, uncertain writes and invalid payloads; log operation and local trace ID, not exception text. No declared correlation ID in scoped error bodies. |
| 7 | Sensitive data | PII in JSON. Explicit Logging.LoggerFactory; LogRequestBody off, no response bodies, credentials or query data logged. No form keys. |
| 8 | Environment | ServerEnvironment.Us (default) / Eu: Production `https://{site}.chargify.com` / `https://{site}.ebilling.maxio.com`; Ebb both `https://events.chargify.com/{site}` unused. No sandbox enum. Only Production.Us with sandbox site for dev/tests or trusted verbatim override; deploy separate site configuration for live. |
| 9 | Concurrency | EF primary keys below, shared SQL database in production; in-memory for local verification only. |
| 10 | Partial results | No incomplete offer sets: abort browse/enrollment at cap, not success. |
| 11 | Unknown outcomes | Immediately re-read after ambiguous POST including transport loss or malformed success. If unresolved retain claim, return pending and reconcile before further writes. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
|---|---|---|---|---|
| CreateCustomer | CatalogContext, site + shopper | EF insert PK conflict | claim save catches DbUpdateException or in-memory ArgumentException; confirm existing key or rethrow | `SubscriptionService.TryClaimAsync` → `MaxioBilling.CreateCustomerAsync` |
| CreateSubscription | CatalogContext, site + shopper + plan | EF insert PK conflict | claim save catches DbUpdateException or in-memory ArgumentException; confirm existing key or rethrow | `SubscriptionService.TryClaimAsync` → `MaxioBilling.CreateSubscriptionAsync` |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
|---|---|---|---|
| ListProducts | 100 pages of 200 | HTTP 503 ProblemDetails rather than partial plans or a false rejection | `MaxioBilling.PlansAsync` throws `BillingException`; `BillingRequest.RunAsync` maps to 503 |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
|---|---|---|---|---|
| CreateCustomer | ReadCustomerByReference | same stable shopper reference | `SubscriptionService.WriteOnceAsync` catch → `MaxioBilling.FindCustomerAsync`; pending claims swept by `ReconcileAsync` | `SubscriptionTests.LostResponseReconcilesWithoutResending` (customer) |
| CreateSubscription | ListCustomerSubscriptions | resolved customer ID + deterministic subscription reference and matching product handle | `SubscriptionService.WriteOnceAsync` catch → `FindSubscriptionAsync`; pending claims swept by `ReconcileAsync` | `SubscriptionTests.LostResponseReconcilesWithoutResending` (subscription) |

## 6. Assumptions & Blockers

- `IdentityTokenClaimService.GetTokenAsync` adds the immutable user ID; `BillingRequest.RunAsync` resolves the Identity user. `SubscriptionService.ShopperReference` hashes the ID; `MaxioBilling.CreateCustomerAsync` takes the account email and uses the generic display name “eShop Shopper” because Identity lacks names. No caller override.
- `SubscriptionService.SubscribeAsync` allows one enrollment per shopper and handle. Return the live subscription on replay (200), not a new invoice; `WriteOnceAsync` and `Confirmed` return 409 while in progress. `BillingReconciler` rechecks ambiguous writes without resending; `ReconcileAsync` releases an hour-old pending claim only after a successful negative read.
- No planning blocker. In-memory claims and identities are disposable; durable cross-instance protection requires the existing relational store and schema migration.

## 7. Source labels

SDK paths use the plugin root `sdk/dotnet/`; shortened source paths start under `src/MaxioAdvancedBilling/`. Application choices above are not provider guarantees.
