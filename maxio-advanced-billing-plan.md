# Maxio Advanced Billing integration plan

## Scope and sequence
1. Configure the SDK and durable Identity database claims; read site currency and invoicing mode with `ReadSite`, and list offered products with `ListProductsForProductFamily`.
2. Claim a customer, look it up with `ReadCustomerByReference`, or create it with `CreateCustomer`.
3. Claim a user/product subscription, look it up with `FindSubscription`, or create it with `CreateSubscription`.
4. Show current provider data with `ListCustomerSubscriptions`; reconcile unresolved claims by reference.

## CONTRACT SHEET
Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

| Controller and signature | Request and body | Response | Error and pagination | Source |
| --- | --- | --- | --- | --- |
| `Sites.ReadSite(RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | no request record | required `SiteResponse.site`; nullable `currency: string?`, `relationship_invoicing_enabled: bool?` | B raw; no pagination | `map/operations/Sites.md`, `Models/SiteResponse.cs`, `Models/Site.cs` |
| `ProductFamilies.ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `ProductFamilyId: string` required, `Page: int`, `PerPage: int`, `IncludeArchived: bool?`; family handle prefixed `handle:` | `IReadOnlyList<ProductResponse>`; `product` required, Product `id`, `handle`, `name`, `price_in_cents`, `interval`, `interval_unit`, `archived_at` nullable | A: `ListProductsForProductFamilyError.TryGetString` 404, raw fallback; page and per_page (max 200) | `map/operations/ProductFamilies.md`, `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`, `Models/Product.cs` |
| `Customers.ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | required `Reference: string` | `CustomerResponse.customer` required; `Customer.id: int?`, `reference: string?` | B raw; no pagination | `map/operations/Customers.md`, `Models/Customer.cs` |
| `Customers.CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Body: CreateCustomerRequest?`; required `customer: CreateCustomer`; required `first_name`, `last_name`, `email` strings; `reference: string?` | same customer envelope | A: `CreateCustomerError.TryGetCustomerErrorResponseModel` 422, raw fallback; no pagination; no caller idempotency key | `map/operations/Customers.md`, `Models/CreateCustomer.cs` |
| `Subscriptions.FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Reference: string?` | `SubscriptionResponse.subscription: Subscription?`; `id`, `reference`, `state`, `product_price_in_cents`, `currency`, `current_period_ends_at`, `next_assessment_at`, `product`, `customer` nullable | A: `FindSubscriptionError.TryGetNoContent` 404, raw fallback; no pagination | `map/operations/Subscriptions.md`, `Models/Subscription.cs` |
| `Subscriptions.CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Body: CreateSubscriptionRequest?`; required `subscription: CreateSubscription`; `product_handle`, `customer_id`, `reference` optional in model but product and customer required by endpoint; `payment_collection_method: CollectionMethod?` is `remittance` or `invoice`, according to site invoicing mode | same subscription envelope, including `payment_collection_method` and `balance_in_cents` | A: `CreateSubscriptionError.TryGetErrorListResponseModel` 422, raw fallback; no pagination; no caller idempotency key | `map/operations/Subscriptions.md`, `Models/CreateSubscription.cs`, `Models/Enums/CollectionMethod.cs`, `Api/Subscriptions.cs` |
| `Customers.ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | required `CustomerId: int` | list of subscription envelopes as above | B raw; no pagination stated | `map/operations/Customers.md` |

### CROSS-OPERATION INVARIANTS
| Invariant | Operations | Enforced where |
| --- | --- | --- |
| A product handle must be in the offered family list. | `CreateSubscription` ← `ListProductsForProductFamily` | Subscription service before claim and write |
| Customer id must be the user's resolved provider customer. | `CreateSubscription` ← `ReadCustomerByReference` / `CreateCustomer` | Subscription service before write |

Enums used for display preserve provider wire values; `SubscriptionState` values include active, trialing, pending, past_due, canceled and other states in `Models/Enums/SubscriptionState.cs`; interval units are returned from Product. `CollectionMethod` has automatic, remittance, prepaid and invoice; remittance applies to the current invoicing architecture. Basic auth uses API key as username and `x` as password. Production/Us uses `https://{site}.chargify.com`; Production/Eu uses `https://{site}.ebilling.maxio.com`; Ebb/Us and Ebb/Eu use `https://events.chargify.com/{site}`. Only Production is used; the site is the sandbox, and `Maxio:BaseUrl` overrides its URL. SDK has no separate sandbox enum. SDK client is singleton, using injected HttpClient and options; secrets reload on restart.

## Trap notes
| Step | Hazard |
| --- | --- |
| Configure client | Client lifetime and DNS changes affect availability. MUST load maxio-advanced-billing:dotnet-client-initialization |
| Authenticate | Missing credentials otherwise fail at request time. MUST load maxio-advanced-billing:dotnet-authentication |
| Call provider | A single request record carries each call's inputs. MUST load maxio-advanced-billing:dotnet-calling-endpoints |
| Map models | Response envelopes and open enums can be misread. MUST load maxio-advanced-billing:dotnet-models |
| Handle errors | Malformed success and error responses bypass typed error catches. MUST load maxio-advanced-billing:dotnet-error-handling |
| Resilience | Timeout, retry, logging, server overrides, and paging have non-obvious behavior. MUST load maxio-advanced-billing:dotnet-configuration-resilience |
| Test | Failures can occur after a provider write. MUST load maxio-advanced-billing:dotnet-testing |

## REQUIRED READING
All seven skills named in trap notes above, before implementation.
A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## PRODUCTION READINESS
| Concern | Decision |
| --- | --- |
| Credential fail-fast | Validate `Maxio:ApiKey`, `Maxio:Subdomain` unless BaseUrl supplied, and `Maxio:ProductFamilyHandle` at startup. |
| Secret sourcing & rotation | IConfiguration/user-secrets; singleton captures settings once; restart to rotate. |
| Total timeout | Disable retries; 15 seconds per provider operation with bounded cancellation. |
| Write retries | Disabled for customer and subscription creates. |
| Idempotency and ambiguous writes | Neither create has a request key; persist claims before calls and reconcile by stable reference; keep unresolved claims to prevent duplicates. |
| Observability | Log failure type/status and overdue claim references without bodies, credentials, or personal data; the scoped error models do not document a provider correlation field. |
| Sensitive data | Customer requests contain email/name; body logging off and LoggerFactory explicit. |
| Environment | Sandbox site in configuration; no SDK sandbox enum; URL override honored. |
| Duplicate prevention | Identity database primary-key claims reject simultaneous creation, including in-memory; see claims. |
| Partial results | Plans report `hasMore` if page cap reached; subscription listing has no paging input. |
| Unknown outcomes | Claims remain pending; periodic reconciliation looks up by reference and records found provider IDs. |

### DUPLICATE CLAIMS
| Write | Where the claim is stored | What rejects the second one | Where rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| CreateCustomer | Identity DB primary-key claim | primary key | `SubscriptionService.Claim` catches duplicate save | `SubscriptionService.Claim` → `SubscriptionService.EnsureCustomer` (`Customers.CreateCustomer`) |
| CreateSubscription | Identity DB primary-key claim | primary key | `SubscriptionService.Claim` catches duplicate save | `SubscriptionService.Claim` → `SubscriptionService.Subscribe` (`Subscriptions.CreateSubscription`) |

### PAGED READS
| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| ListProductsForProductFamily | 20 pages of 200 | `PlanList.HasMore` | `SubscriptionService.GetOffers` |

### UNKNOWN OUTCOMES
| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| CreateCustomer | ReadCustomerByReference | stable customer reference | `SubscriptionService.EnsureCustomer`, `ReconcilePending` | `SubscriptionFlowTests.LostResponsesAreReconciledWithoutRepeatingEitherWrite`, `PendingWriteIsReconciledOnLaterSweep` |
| CreateSubscription | FindSubscription | stable subscription reference | `SubscriptionService.Subscribe`, `ReconcilePending` | `SubscriptionFlowTests.LostResponsesAreReconciledWithoutRepeatingEitherWrite`, `PendingWriteIsReconciledOnLaterSweep` |

## Assumptions & Blockers
One subscription per user and product is the repeat-click rule. Pending writes without a provider match remain blocked for operator investigation, because an absent lookup is not proof the write cannot complete later. Identity's in-memory database intentionally loses claims at restart; production uses SQL Server and its migrations. Plans requiring payment capture are outside this flow.
