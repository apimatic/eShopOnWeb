# Maxio Advanced Billing — PublicApi

## 1. Scope & sequence

1. Register the plugin SDK in PublicApi, validate configuration, require JWT on all three new endpoints. Leave checkout untouched.
2. GET `/api/subscription-plans`: `ListProductsForProductFamily` by configured handle; offer unarchived, selectable recurring products only.
3. POST `/api/subscriptions`: repeat that list and validate the selected handle **before writes**. Resolve Identity user, `ReadCustomerByReference` → claim and `CreateCustomer` only if absent. `FindSubscription` → claim and `CreateSubscription` only if absent. Reconcile both writes; project provider plan, amount, state and next assessment.
4. GET `/api/my-subscriptions`: `ReadCustomerByReference` → `ListCustomerSubscriptions`; no customer means empty. Verify ownership; use provider values, not local billing snapshots. Test lost replies, races, scope and sandbox round-trip.

## 2. CONTRACT SHEET

Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.

Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Signatures below retain generated spelling. Type key for all rows: controller `MaxioAdvancedBilling.Api.<Controller>`, request `MaxioAdvancedBilling.Requests.<Controller>.<Record>`, body/envelope/inner records `MaxioAdvancedBilling.Models.<Record>`, enum `MaxioAdvancedBilling.Models.Enums.<Type>`, A errors `MaxioAdvancedBilling.Errors.<Operation>Error`, options `MaxioAdvancedBilling.Core.RequestOptions`. All calls return `Task<response>`. `!` required, `?` nullable/optional, `=` default. Sources relative to plugin `sdk/dotnet/`; file stems under `src/MaxioAdvancedBilling/` match type names.

| Controller | Signature | Request members in scope | Body | Response (fields below) | Error | Pages | Source |
|---|---|---|---|---|---|---|---|
| ProductFamilies | `ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `ProductFamilyId:string!` = `handle:` + configured family, `Page:int=1`, `PerPage:int=20` (max 200), `IncludeArchived:bool?` false | — | `IReadOnlyList<ProductResponse>` → `Product(product):Product!` | A `ListProductsForProductFamilyError.TryGetString(out string?)` 404 | manual `page`, `per_page` | map/operations/ProductFamilies.md; Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs; Models/ProductResponse.cs |
| Customers | `ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Reference:string!` query `reference` | — | `CustomerResponse` → `Customer(customer):Customer!` | B | none | map/operations/Customers.md; Requests/Customers/ReadCustomerByReferenceRequest.cs; Models/CustomerResponse.cs |
| Customers | `CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Body:CreateCustomerRequest?` | `Customer(customer):CreateCustomer!` → `FirstName(first_name), LastName(last_name), Email(email):string!`, `Reference(reference):string?` unique when supplied. Omit address, locale and tax identifiers. | `CustomerResponse` → `Customer(customer):Customer!` | A `CreateCustomerError.TryGetCustomerErrorResponseModel(out CustomerErrorResponseModel?)` 422 | none | map/operations/Customers.md; Api/Customers.cs; Models/CreateCustomerRequest.cs, CreateCustomer.cs |
| Subscriptions | `FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Reference:string?` query `reference`, always supply | — | `SubscriptionResponse` → `Subscription(subscription):Subscription?` | A `FindSubscriptionError.TryGetNoContent(out RawError?)` 404 | none | map/operations/Subscriptions.md; Requests/Subscriptions/FindSubscriptionRequest.cs; Models/SubscriptionResponse.cs |
| Subscriptions | `CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Body:CreateSubscriptionRequest?` | `Subscription(subscription):CreateSubscription!` → `ProductHandle(product_handle):string?` instead of product ID, `CustomerId(customer_id):int?` instead of customer reference/attributes, `Reference(reference):string?` for subscription. `PaymentCollectionMethod(payment_collection_method):CollectionMethod?` optional. Omit price point overrides, components, payment profile/card and custom prices. | `SubscriptionResponse` → `Subscription(subscription):Subscription?` | A `CreateSubscriptionError.TryGetErrorListResponseModel(out ErrorListResponseModel?)` 422 | none | map/operations/Subscriptions.md; Api/Subscriptions.cs; Models/CreateSubscriptionRequest.cs, CreateSubscription.cs |
| Customers | `ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `CustomerId:int!` provider customer ID | — | `IReadOnlyList<SubscriptionResponse>` → `Subscription(subscription):Subscription?` | B | none; all for customer | map/operations/Customers.md; Api/Customers.cs; Requests/Customers/ListCustomerSubscriptionsRequest.cs |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
|---|---|---|
| Caller-selected product handle must exactly match an offered product from the configured family, not merely exist on the site. | `CreateSubscription` ← `ListProductsForProductFamily` | `SubscribeAsync` checks the same filtered set as plans before any create; pass the matched handle. |
| Customer ID comes only from the JWT user's verified reference match or matching create result, never the payload. | `CreateSubscription`, `ListCustomerSubscriptions` ← `ReadCustomerByReference` / `CreateCustomer` | Validate returned reference and positive ID before use; verify subscription customer and selected product on reconciliation. |

| Model | Members read | Source |
|---|---|---|
| `MaxioAdvancedBilling.Models.Product` | `Handle(handle), Name(name):string?`, `PriceInCents(price_in_cents):long?`, `Interval(interval):int?`, `IntervalUnit(interval_unit):IntervalUnit?`, `ArchivedAt(archived_at):DateTimeOffset?`, `RequireCreditCard(require_credit_card):bool?`, `ProductFamily(product_family):ProductFamily?` → `Handle(handle):string?` | Models/Product.cs, ProductFamily.cs |
| `MaxioAdvancedBilling.Models.Customer` | `Id(id):int?`, `Reference(reference):string?` | Models/Customer.cs |
| `MaxioAdvancedBilling.Models.Subscription` | `Id(id):int?`, `Reference(reference), Currency(currency):string?`, `Customer(customer):Customer?`, `Product(product):Product?` (can be productless), `ProductPriceInCents(product_price_in_cents):long?`, `State(state):SubscriptionState?`, `NextAssessmentAt(next_assessment_at):DateTimeOffset?`. Prefer subscription amount over embedded product price; never invent a date. | Models/Subscription.cs; Api/Customers.cs |
| `MaxioAdvancedBilling.Models.Enums.IntervalUnit` | Day=day, Month=month | Models/Enums/IntervalUnit.cs |
| `MaxioAdvancedBilling.Models.Enums.SubscriptionState` | Pending=pending, FailedToCreate=failed_to_create, Trialing=trialing, Assessing=assessing, Active=active, SoftFailure=soft_failure, PastDue=past_due, Suspended=suspended, Canceled=canceled, Expired=expired, Paused=paused, Unpaid=unpaid, TrialEnded=trial_ended, OnHold=on_hold, AwaitingSignup=awaiting_signup. Preserve unknown wire values. | Models/Enums/SubscriptionState.cs |
| `MaxioAdvancedBilling.Models.Enums.CollectionMethod` | Automatic=automatic, Remittance=remittance, Prepaid=prepaid, Invoice=invoice. Current relationship invoicing supports remittance/automatic/prepaid; legacy statements invoice/automatic. | Models/Enums/CollectionMethod.cs |
| `MaxioAdvancedBilling.Core.Exceptions.ApiException<TError>` | A also has `TryGetRawError(out RawError?)`; B uses `MaxioAdvancedBilling.Core.ErrorResponse.RawError`: `StatusCode`, `ReadAsBytes()`, `ReadAsString()`, `ReadAsJson<T>()`. Customer 422 `Errors(errors):MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse?`; subscription 422 `Errors(errors):IReadOnlyList<string>!`. No declared correlation ID. | sdk-map.md; Models/CustomerErrorResponseModel.cs, ErrorListResponseModel.cs |
| Client | `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient httpClient, MaxioAdvancedBillingClientOptions options)` or `AddMaxioAdvancedBillingClient`. `MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions.BasicAuth` = `MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials` with required string `Username` from `Maxio:ApiKey`, required string `Password` literal `x`. | sdk-map.md; Core/Authentication/Basic/BasicAuthCredentials.cs; ServiceCollectionExtensions.cs |
| Servers | `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (default), `.Eu`. Production: `https://{site}.chargify.com` / `https://{site}.ebilling.maxio.com`; Ebb both `https://events.chargify.com/{site}`. Site defaults to placeholder `subdomain`; set `Server.Production.Us.Site` or override `Server.Production.Us.BaseUrl` verbatim. | sdk-map.md — Servers & auth |

## 3. Trap notes

- 1: SDK lifetime and transport ownership mistakes cause stale connections. **MUST load maxio-advanced-billing:dotnet-client-initialization**
- 1: Wrong credential placement can silently select unintended credentials. **MUST load maxio-advanced-billing:dotnet-authentication**
- 1–4: Server selection, timeout scope, retries and page limits can misroute, duplicate or truncate work. **MUST load maxio-advanced-billing:dotnet-configuration-resilience**
- 2–4: Wrong request or envelope shape breaks calls. **MUST load maxio-advanced-billing:dotnet-calling-endpoints**
- 2–4: Optional nested records and open enums can misrepresent billing state. **MUST load maxio-advanced-billing:dotnet-models**
- 3: Mistaking a failed read for absence can duplicate billing. **MUST load maxio-advanced-billing:dotnet-error-handling**
- 4: Mocking above serialization misses ambiguous provider replies. **MUST load maxio-advanced-billing:dotnet-testing**

## 4. REQUIRED READING

| Skill | Step |
|---|---|
| maxio-advanced-billing:dotnet-integrate-maxio-advanced-billing | Workflow and closure |
| maxio-advanced-billing:dotnet-getting-started | SDK source, project reference, map |
| maxio-advanced-billing:dotnet-client-initialization | 1 DI |
| maxio-advanced-billing:dotnet-authentication | 1 credentials |
| maxio-advanced-billing:dotnet-configuration-resilience | 1–4 budgets, logging, paging |
| maxio-advanced-billing:dotnet-calling-endpoints | 2–4 calls |
| maxio-advanced-billing:dotnet-models | 2–4 projections |
| maxio-advanced-billing:dotnet-error-handling | a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`). |
| maxio-advanced-billing:dotnet-testing | 4 transport tests |

## 5. PRODUCTION READINESS

| # | Concern | Decision |
|---|---|---|
| 1 | Credential fail-fast | Validate `Maxio:ApiKey`, `Maxio:ProductFamilyHandle` and either `Maxio:Subdomain` or a valid absolute `Maxio:BaseUrl` at startup. Reject blank required values. Basic password is fixed by contract. |
| 2 | Secret sourcing & rotation | Bind `Maxio` via IConfiguration; populate development user-secrets outside repo. Options constructed once on first singleton resolution; restart on rotation. |
| 3 | Total timeout budget | Linked cancellation token bounds endpoint billing work to 30 s including reads/retries; 5 s per attempt. Retain pending claims if cancelled without time for reconciliation. |
| 4 | Write-retry ownership | Set `RequestOptions.MaxRetries = 0` for both POSTs, including 408/425/429/503 that would otherwise be retried. Allow one SDK retry on reads. |
| 5 | Idempotency | Neither write request record has a key. Deterministic customer reference per user and subscription reference per user/product; do not assume subscription uniqueness at provider. |
| 6 | Observability | Info for completion/reuse, warning for refusal or pending reconciliation, error for upstream outages; operation, status and app trace ID only. No provider correlation field declared in these error models. |
| 7 | Sensitive data | Customer names/email/references are sensitive. Explicit `LoggerFactory`, `LogRequestBody` off, disable HTTP URL/body diagnostics; no form fields (JSON only). No raw exceptions or upstream bodies returned. |
| 8 | Environment selection | Only Production group used; Us site from configuration, override base address for other hosts. Ebb unused. No sandbox enum: use isolated sandbox site/key for dev and verification; tests stub transport. See server table for both regions. |
| 9 | Duplicate prevention | Persist and commit each claim before POST. On contention re-read rather than post. Record provider ID on success; release only on definite refusal. |
| 10 | Partial results | Fail closed with 503 ProblemDetails if catalog cap reached with more possible results; no partial offers or enrollment. |
| 11 | Unknown outcomes | Re-read exact reference after lost response, timeout, 5xx or malformed success. Match owner/product before recording success. Reconcile pending claims on subsequent access and via `BillingReconciliation`. Only an explicit not-found after 24 hours releases a stale pending claim; a new signup still requires a fresh lookup and shopper request. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
|---|---|---|---|---|
| CreateCustomer | CatalogContext billing claim keyed by customer reference | Primary key on committed insert | Claim save catches duplicate DbUpdateException (SQL) or duplicate ArgumentException (InMemory); verify existing key, propagate unrelated errors | `BillingService.TryClaimAsync` → `MaxioGateway.CreateCustomerAsync` |
| CreateSubscription | CatalogContext billing claim keyed by subscription reference | Primary key on committed insert | Claim save catches duplicate DbUpdateException (SQL) or duplicate ArgumentException (InMemory); verify existing key, propagate unrelated errors | `BillingService.TryClaimAsync` → `MaxioGateway.CreateSubscriptionAsync` |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
|---|---|---|---|
| ListProductsForProductFamily | 20 pages of 200, stop on short page | 503 ProblemDetails if final page full | `MaxioGateway.PlansAsync` → `BillingEndpoint.RunAsync` |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
|---|---|---|---|---|
| CreateCustomer | ReadCustomerByReference | Same app user reference as create | `BillingService.EnsureAsync` catch → `MaxioGateway.FindCustomerAsync`; `BillingService.ReconcileAsync` sweeps pending | `SubscriptionTests.RecoversLostRepliesByReference(true, false, false)` |
| CreateSubscription | FindSubscription | Same user/product reference as create; check customer and product | `BillingService.EnsureAsync` catch → `MaxioGateway.FindSubscriptionAsync`; `BillingService.ReconcileAsync` sweeps pending | `SubscriptionTests.RecoversLostRepliesByReference(false, true, false)` |

## 6. Assumptions & Blockers

- `BillingService.SubscribeAsync` selects by product handle and permits one enrollment per user/handle. Cancellation, re-enrollment, metering and card capture are out of scope. `IdentityTokenClaimService.GetTokenAsync` includes the stable Identity ID; `BillingService.ShopperAsync` resolves it to the local account and email. `MaxioGateway.CreateCustomerAsync` uses the display name “eShop Shopper” because the profile lacks name fields.
- Sandbox verified: `MaxioGateway.FindCustomerAsync` recognizes HTTP 404 only; malformed successes and transport errors are not absence. Default collection was rejected without a payment method. `MaxioGateway.CreateSubscriptionAsync` explicitly selects `CollectionMethod.Remittance` for invoiced, cardless enrollment, never a fallback retry.
- No planning blocker. SQL claims need a migration; in-memory claims last only for the run. The build needs the installed plugin SDK project reference.

## 7. Source labels

Map and type paths above are relative to plugin `sdk/dotnet/` and its `src/MaxioAdvancedBilling/` respectively. UNVERIFIED denotes live behavior; application choices are separate from SDK contracts.
