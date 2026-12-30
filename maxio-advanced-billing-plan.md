# Maxio Advanced Billing integration plan

## 1. Scope and sequence
1. Configure the SDK, secrets, durable claims and authenticated endpoints.
2. List offered plans with `ProductFamilies.ListProductsForProductFamily`.
3. Claim the customer, reconcile with `Customers.ReadCustomerByReference`, and call `Customers.CreateCustomer` if absent.
4. Claim the subscription, reconcile with `Subscriptions.FindSubscription`, then call `Subscriptions.CreateSubscription` if absent.
5. List customer subscriptions with `Customers.ListCustomerSubscriptions`; verify failure recovery and concurrent requests.

## 2. CONTRACT SHEET
Signatures are generated code, verbatim; each operation with inputs takes ONE request record, constructed with its own property names.
Every SDK type is fully qualified by the namespace implied by its source path.

| Controller and signature | Inputs and body (wire names) | Response / errors / pagination | Source |
| --- | --- | --- | --- |
| `ProductFamilies.ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `ProductFamilyId: string` required, `Page: int=1`, `PerPage: int=20`, `IncludeArchived: bool?`; `handle:` prefix supported | `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>` → required `Product`, `Handle`, `Name`, `PriceInCents`, `Interval`, `IntervalUnit`, `ArchivedAt`; typed `ListProductsForProductFamilyError`: `TryGetString` 404, `TryGetRawError`; page manually | `sdk/dotnet/map/operations/ProductFamilies.md`, `sdk/dotnet/src/MaxioAdvancedBilling/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`, `sdk/dotnet/src/MaxioAdvancedBilling/Models/Product.cs` |
| `Customers.ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Reference: string` required | `CustomerResponse.Customer` required; `Id: int?`, `Reference: string?`; raw error | `sdk/dotnet/map/operations/Customers.md`, `sdk/dotnet/src/MaxioAdvancedBilling/Models/Customer.cs` |
| `Customers.CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Body: CreateCustomerRequest?`; body `Customer (customer): CreateCustomer` required; `FirstName (first_name)`, `LastName (last_name)`, `Email (email)` required strings, `Reference (reference): string?` | `CustomerResponse.Customer`; typed `CreateCustomerError`: `TryGetCustomerErrorResponseModel` 422, `TryGetRawError`; no key or paging | `sdk/dotnet/map/operations/Customers.md`, `sdk/dotnet/src/MaxioAdvancedBilling/Models/CreateCustomer.cs` |
| `Customers.ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `CustomerId: int` required | list of `SubscriptionResponse.Subscription`; raw error; no pagination inputs | `sdk/dotnet/map/operations/Customers.md` |
| `Subscriptions.CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Body: CreateSubscriptionRequest?`; `Subscription (subscription): CreateSubscription` required; `ProductHandle (product_handle): string?` and `CustomerId (customer_id): int?` satisfy alternatives; `Reference (reference): string?`; omit customer attributes and payment attributes | `SubscriptionResponse.Subscription`; typed `CreateSubscriptionError`: `TryGetErrorListResponseModel` 422, `TryGetRawError`; no key or paging | `sdk/dotnet/map/operations/Subscriptions.md`, `sdk/dotnet/src/MaxioAdvancedBilling/Models/CreateSubscription.cs` |
| `Subscriptions.FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Reference: string?` | `SubscriptionResponse.Subscription`; typed `FindSubscriptionError`: `TryGetNoContent` 404, `TryGetRawError` | `sdk/dotnet/map/operations/Subscriptions.md` |

Subscription fields: `Id (id): int?`, `State (state): SubscriptionState?`, `Product (product): Product?`, `ProductPriceInCents (product_price_in_cents): long?`, `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?`, `Currency (currency): string?`, `Reference (reference): string?` (`sdk/dotnet/src/MaxioAdvancedBilling/Models/Subscription.cs`). State and interval are open string enums; preserve their string values. `PaymentCollectionMethod (payment_collection_method): CollectionMethod?` is set to `CollectionMethod.Remittance` (`remittance`), so the subscription is invoiced rather than charging a saved payment method (`sdk/dotnet/src/MaxioAdvancedBilling/Models/Enums/CollectionMethod.cs`). Sandbox automatic collection rejected the signup with no payment method.

Client: `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions)`; `MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials` username API key and password `x`; `MaxioAdvancedBilling.Servers.ServerEnvironment.Us`; `Server.Production.Us.Site` or `BaseUrl`. Servers: Production US `https://{site}.chargify.com`, EU `https://{site}.ebilling.maxio.com`; Ebb US/EU `https://events.chargify.com/{site}`. Scope uses Production only. No sandbox enum; sandbox site is supplied by configuration (`sdk/dotnet/sdk-map.md`).

### CROSS-OPERATION INVARIANTS
| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The submitted product handle is among unarchived plans returned for the configured family | `CreateSubscription` ← `ListProductsForProductFamily` | before claiming or calling `CreateSubscription` |
| Customer ID belongs to the authenticated user's reference | `CreateSubscription` ← `ReadCustomerByReference` / `CreateCustomer` | before subscription creation |

## 3. Trap notes
| Step | Hazard |
| --- | --- |
| Client | Client lifetime and DI determine when settings are captured. MUST load maxio-advanced-billing:dotnet-client-initialization |
| Authentication | Credential configuration and missing values affect startup. MUST load maxio-advanced-billing:dotnet-authentication |
| Calls | The SDK request and envelope types determine the wire request. MUST load maxio-advanced-billing:dotnet-calling-endpoints |
| Models | Open enum values and nullable envelopes affect decoding. MUST load maxio-advanced-billing:dotnet-models |
| Error boundary | Status-specific errors and malformed responses have different exception types. MUST load maxio-advanced-billing:dotnet-error-handling |
| Resilience | Timeout, retries, overrides, logging and pagination change operational guarantees. MUST load maxio-advanced-billing:dotnet-configuration-resilience |
| Verification | Transport failures need a realistic SDK seam. MUST load maxio-advanced-billing:dotnet-testing |

## 4. REQUIRED READING
- maxio-advanced-billing:dotnet-client-initialization · client construction
- maxio-advanced-billing:dotnet-authentication · credentials
- maxio-advanced-billing:dotnet-calling-endpoints · SDK calls
- maxio-advanced-billing:dotnet-models · model conversions
- maxio-advanced-billing:dotnet-error-handling · error boundary
- maxio-advanced-billing:dotnet-configuration-resilience · resilience
- maxio-advanced-billing:dotnet-testing · test seam

A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS
| Concern | Decision |
| --- | --- |
| Credential fail-fast | Bind `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, `Maxio:BaseUrl`; validate key, family and either subdomain or override at startup. |
| Secret sourcing and rotation | Development user-secrets; deployment configuration provider; singleton captures settings, restart for rotation. |
| Timeout | Request workflow budget 15 seconds; 5 seconds per attempt, one read retry. A failed write gets a separate 15-second recovery budget. |
| Retry | One retry on reads; zero on writes. |
| Idempotency and ambiguous writes | Neither write exposes a key; durable primary-key claims precede calls; references permit lookup; retain unknown claims until reconciled. Explicit 401/403/404 refusals release their claims; other uncertain outcomes remain claimed. |
| Observability | Log sanitized provider status and exception type, never payload or credentials; the typed error body used here documents no correlation ID. |
| Sensitive data | Customer name/email in JSON; explicitly set logger factory, disable body logging; no forms are sent. |
| Environment | US Production group uses configured sandbox subdomain or literal override; Ebb unused. Site deployment controls sandbox versus production. |
| Concurrent duplicates | Database primary-key claims before either write; SQL Server durable; in-memory is demonstration only. |
| Partial results | Plans list reports `truncated`; subscription list has no pagination parameters in SDK. |
| Unknown outcomes | Keep claims and reconcile by reference on subsequent requests; do not resend unknown writes. |
| Missing local records | Query customer reference at provider before reporting no subscriptions. |

### DUPLICATE CLAIMS
| Write | Where the claim is stored | What rejects the second one | Where rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| Customer | Identity database | primary key | `Claim` catches the insert exception | `SubscriptionBillingService.Claim` → `SubscriptionBillingService.EnsureCustomer` (`CreateCustomer`) |
| Subscription | Identity database | primary key | `Claim` catches the insert exception | `SubscriptionBillingService.Claim` → `SubscriptionBillingService.Subscribe` (`CreateSubscription`) |

### PAGED READS
| Read | What caps it | How caller learns answer was cut short | Where in the code |
| --- | --- | --- | --- |
| Plans | 20 pages of 200 | `truncated` | `SubscriptionBillingService.GetPlans` |

### UNKNOWN OUTCOMES
| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| Customer | `ReadCustomerByReference` | user/site-derived customer reference | `SubscriptionBillingService.EnsureCustomer` catch and `ReconcilePending` worker | `LostWriteResponseIsReconciledWithoutResending`, `UnknownWriteStaysClaimedUntilProviderMakesItVisible` |
| Subscription | `FindSubscription` | user/site/plan-derived subscription reference | `SubscriptionBillingService.Subscribe` catch and `ReconcilePending` worker | `LostWriteResponseIsReconciledWithoutResending`, `UnknownWriteStaysClaimedUntilProviderMakesItVisible` |

## 6. Assumptions & blockers
The request explicitly permits in-memory storage to lose mappings at restart; SQL Server is required for durable production claims. A provider reference that is not visible immediately after an unknown write cannot prove failure, so unresolved claims must remain blocked. Customer and subscription references are deterministic per local user and plan; a different local user after an in-memory reset is a different identity. A single user can subscribe once per plan; subsequent requests return the existing subscription.

## 7. Source labels
SDK references above are relative to the plugin root; application persistence and concurrency decisions are local design decisions. Live behavior of responses and reference lookups remains UNVERIFIED until sandbox testing.
