# Maxio Advanced Billing integration plan

## Scope and sequence

| Step | Work | SDK operations |
| --- | --- | --- |
| 1 | Bind PublicApi configuration and register the bundled SDK client | None |
| 2 | Discover offered plans by configured family handle and get site currency | ListProductsForProductFamily, ReadSite |
| 3 | Resolve the JWT subject to an Identity user and enroll once per user and plan handle | ReadCustomerByReference, CreateCustomer, FindSubscription, CreateSubscription |
| 4 | Read the account's current subscriptions from Maxio | ReadCustomerByReference, ListCustomerSubscriptions |
| 5 | Exercise the routes, concurrent writes, and unknown outcomes | Same operations against the SDK transport stub and the seeded sandbox |

## CONTRACT SHEET

Signatures are generated code, verbatim. Each operation with input takes ONE request record first, built with an object initializer using its own properties. An operation with no input takes none.
Every SDK type here is fully qualified using the namespace declared in its map-named source.

Paths below are relative to the plugin's `sdk/dotnet/`. Each signature takes optional `MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null` and `System.Threading.CancellationToken cancellationToken = default` as its final parameters. Read-only requests carry no body.

| Controller and signature before optional parameters | Request and body members used | Response fields read | Error | Pagination and source |
| --- | --- | --- | --- | --- |
| `ProductFamilies.ListProductsForProductFamily(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest request, …)` | `ProductFamilyId: string` required, accepts `handle:` prefix. `Page: int = 1`, `PerPage: int = 20` (max 200), `IncludeArchived: bool?` | `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>` with required `Product (product): MaxioAdvancedBilling.Models.Product`. Read nullable `Handle (handle): string?`, `Name (name): string?`, `Description (description): string?`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): MaxioAdvancedBilling.Models.Enums.IntervalUnit?`, `ArchivedAt (archived_at): DateTimeOffset?`, `RequireCreditCard (require_credit_card): bool?` | A, `MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError.TryGetString(out string?)` (404), `TryGetRawError(out MaxioAdvancedBilling.Core.ErrorResponse.RawError?)` | Manual pages per request member docs. `map/operations/ProductFamilies.md`, `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`, `Models/ProductResponse.cs`, `Models/Product.cs` |
| `Sites.ReadSite(…)` | None | `MaxioAdvancedBilling.Models.SiteResponse.Site (site): MaxioAdvancedBilling.Models.Site` required. `Currency (currency): string?`, `Test (test): bool?` | B, raw error | Unpaged. `map/operations/Sites.md`, `Models/SiteResponse.cs`, `Models/Site.cs` |
| `Customers.ReadCustomerByReference(MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest request, …)` | `Reference: string` required | `MaxioAdvancedBilling.Models.CustomerResponse.Customer (customer): MaxioAdvancedBilling.Models.Customer` required. Read `Id (id): int?` and `Reference (reference): string?` | B, raw error. 404 treated as absence | Unpaged. `map/operations/Customers.md`, `Requests/Customers/ReadCustomerByReferenceRequest.cs`, `Models/CustomerResponse.cs`, `Models/Customer.cs` |
| `Customers.CreateCustomer(MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest request, …)` | `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?`. Set required `Customer (customer): MaxioAdvancedBilling.Models.CreateCustomer` with required `FirstName (first_name): string`, `LastName (last_name): string`, `Email (email): string` and optional `Reference (reference): string?`. Other metadata omitted | Same CustomerResponse as lookup | A, `MaxioAdvancedBilling.Errors.CreateCustomerError.TryGetCustomerErrorResponseModel(out MaxioAdvancedBilling.Models.CustomerErrorResponseModel?)` (422), `TryGetRawError(out MaxioAdvancedBilling.Core.ErrorResponse.RawError?)` | Unpaged. `map/operations/Customers.md`, `Requests/Customers/CreateCustomerOperationRequest.cs`, `Models/CreateCustomerRequest.cs`, `Models/CreateCustomer.cs`, `Models/CustomerErrorResponseModel.cs` |
| `Subscriptions.FindSubscription(MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest request, …)` | `Reference: string?` set | `MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription (subscription): MaxioAdvancedBilling.Models.Subscription?`. Read nullable `Id (id): int?`, `Reference (reference): string?`, `Customer (customer): MaxioAdvancedBilling.Models.Customer?`, `Product (product): MaxioAdvancedBilling.Models.Product?`, `ProductPriceInCents (product_price_in_cents): long?`, `State (state): MaxioAdvancedBilling.Models.Enums.SubscriptionState?`, `Currency (currency): string?`, `NextAssessmentAt (next_assessment_at): DateTimeOffset?`, `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?`. Product fields as above | A, `MaxioAdvancedBilling.Errors.FindSubscriptionError.TryGetNoContent(out MaxioAdvancedBilling.Core.ErrorResponse.RawError?)` (404), `TryGetRawError(out MaxioAdvancedBilling.Core.ErrorResponse.RawError?)` | Unpaged. `map/operations/Subscriptions.md`, `Requests/Subscriptions/FindSubscriptionRequest.cs`, `Models/SubscriptionResponse.cs`, `Models/Subscription.cs` |
| `Subscriptions.CreateSubscription(MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest request, …)` | `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?`. Set required `Subscription (subscription): MaxioAdvancedBilling.Models.CreateSubscription` with optional `ProductHandle (product_handle): string?`, `CustomerId (customer_id): int?`, `Reference (reference): string?`. Omit alternative selectors, payment details, and add-ons. Product determines card requirements | Same SubscriptionResponse as lookup | A, `MaxioAdvancedBilling.Errors.CreateSubscriptionError.TryGetErrorListResponseModel(out MaxioAdvancedBilling.Models.ErrorListResponseModel?)` (422), `TryGetRawError(out MaxioAdvancedBilling.Core.ErrorResponse.RawError?)` | Unpaged. `map/operations/Subscriptions.md`, `Requests/Subscriptions/CreateSubscriptionOperationRequest.cs`, `Api/Subscriptions.cs`, `Models/CreateSubscriptionRequest.cs`, `Models/CreateSubscription.cs`, `Models/ErrorListResponseModel.cs` |
| `Customers.ListCustomerSubscriptions(MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest request, …)` | `CustomerId: int` required | `IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>` as above. Product can be null for some catalogs | B, raw error | Unpaged. `map/operations/Customers.md`, `Requests/Customers/ListCustomerSubscriptionsRequest.cs`, `Api/Customers.cs` |

Case B throws `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`. Case A uses the same generic exception with the per-operation error type. Written provider error bodies have no declared correlation-id field. The app uses safe status and type logs.

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The submitted plan handle must be an offered, non-archived product in the configured family that supports card-free enrollment | CreateSubscription ← ListProductsForProductFamily | SubscriptionBilling.SubscribeAsync before any creation |
| The customer ID must belong to the authenticated shopper's stable reference | CreateSubscription, ListCustomerSubscriptions ← ReadCustomerByReference or CreateCustomer | SubscriptionBilling validates provider identity before use |
| A replayed subscription must belong to the authenticated shopper | FindSubscription ← ReadCustomerByReference or CreateCustomer | SubscriptionBilling verifies the matched customer and reference before replay |

| SDK fact | Contract |
| --- | --- |
| Client and credential | `MaxioAdvancedBilling.MaxioAdvancedBillingClient`, `MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions`, `MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials`, API key as username and `x` as password. Source `sdk-map.md` |
| Servers | `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (default) and `Eu`. All calls use Production, with US `https://{site}.chargify.com` and EU `https://{site}.ebilling.maxio.com`. The unused Ebb group uses `https://events.chargify.com/{site}` in both. Use `Server.Production.Us.Site` or `Server.Production.Us.BaseUrl` verbatim. Source `sdk-map.md` |
| Enums used | Return the open enum wire values via `Value`. IntervalUnit declares `day`, `month`. SubscriptionState declares `pending`, `failed_to_create`, `trialing`, `assessing`, `active`, `soft_failure`, `past_due`, `suspended`, `canceled`, `expired`, `paused`, `unpaid`, `trial_ended`, `on_hold`, `awaiting_signup`. CollectionMethod declares `automatic`, `remittance`, `prepaid`, `invoice`. Relationship Invoicing supports `remittance` for invoice payment. Source `Models/Enums/IntervalUnit.cs`, `Models/Enums/SubscriptionState.cs`, and `Models/Enums/CollectionMethod.cs` |

## Trap notes

- Client setup can pin DNS connections for the process lifetime. **MUST load dotnet-client-initialization**
- Blank Basic credentials can surface at first use. **MUST load dotnet-authentication**
- Use the generated request record and preserve the wire values of open enums. **MUST load dotnet-calling-endpoints**, **MUST load dotnet-models**
- A wrong server node ignores overrides. A per-attempt timeout can exceed the caller's deadline after retries. **MUST load dotnet-configuration-resilience**
- A provider error or malformed success can leave a write committed. **MUST load dotnet-error-handling**
- Assert actual transport calls and route outcomes in regression tests. **MUST load dotnet-testing**

## REQUIRED READING

- maxio-advanced-billing:dotnet-client-initialization · client registration
- maxio-advanced-billing:dotnet-authentication · startup credentials
- maxio-advanced-billing:dotnet-calling-endpoints · each SDK operation
- maxio-advanced-billing:dotnet-models · mapping and enums
- maxio-advanced-billing:dotnet-configuration-resilience · transport, pagination, and timeout
- maxio-advanced-billing:dotnet-error-handling · a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).
- maxio-advanced-billing:dotnet-testing · sandbox and transport-stub verification

## PRODUCTION READINESS

| Concern | Decision | Source |
| --- | --- | --- |
| Credentials and rotation | Bind exactly the four `Maxio:` keys. Fail startup if configuration is present but invalid. A fully unconfigured sample host preserves the existing catalog API and reports billing unavailable. Local values enter user-secrets. The singleton picks values up on restart. | YOUR CALL — not in the map |
| Timeouts and retries | 30-second request budget, including the retry delay, with 5-second attempts. One retry for reads and zero per write. | YOUR CALL — not in the map |
| Idempotency and ambiguity | Neither write has a real request-record idempotency key. Reference lookups precede writes and reconcile ambiguous outcomes. A missing match after ambiguity leaves the claim reserved for reconciliation. | `map/operations/Customers.md`, `map/operations/Subscriptions.md`; YOUR CALL — not in the map |
| Observability and sensitive data | Application warnings carry operation, status, and failure class. No provider error body, customer data, auth data, or raw SDK exception in logs/responses. Explicit SDK logger factory with request/response body logging off. JSON only. | YOUR CALL — not in the map |
| Environment | Use configured sandbox subdomain for verification. Verify `Site.Test` before live writes. Base URL overrides the US Production address and can target an isolated stub. | `sdk-map.md`, `Models/Site.cs`; YOUR CALL — not in the map |
| Partial results | Plan read fails at the page cap rather than returning an incomplete catalog. Unpaged account read is consumed in full. | YOUR CALL — not in the map |
| Missing local records | Read by Maxio reference first. No mapping row is needed for account reads. | YOUR CALL — not in the map |

### DUPLICATE CLAIMS

| Write | Claim storage | Second attempt | Where handled |
| --- | --- | --- | --- |
| Customer create | Identity database primary key derived from target and stable customer reference | Unique key rejects a second claim | Shared reservation path in SubscriptionBilling. Check reference after a conflict. Persist provider ID after success and release confirmed rejections |
| Subscription create | Same store, with reference derived from Identity user and selected plan handle | Same unique key rejects a second claim for the same plan | Same reservation path and reconciliation with FindSubscription |

## Assumptions and blockers

- One enrollment per shopper and plan handle. The same request returns the existing live subscription, including its current state. No cancellation, plan changes, or metered-usage actions are in scope.
- Identity stores email and username but no names. Use the username and a generic last name when creating a customer.
- Sandbox verification confirmed 404 for missing references, and the expected recurring prices and next assessment timestamps on active subscriptions. A concurrent replay briefly observed Maxio's pending state before the original enrollment completed.
- The in-memory database preserves claims only for a running host. The existing relational Identity database and its migration provide cross-instance claims and durable ambiguity protection.

## Verification

- The solution builds with the .NET 10 SDK and the PublicApi runs on ASP.NET Core 8. EF reports no pending Identity model changes.
- The sandbox identified itself as a test site. Both seeded plans enrolled with remittance, returned active with their correct monthly prices, and appeared in the account. Concurrent Pro requests shared an ID. An unoffered plan returned 404. All three routes rejected anonymous requests, and the other shopper's account remained empty.
- After an in-memory restart, fresh authentication recovered the same two Maxio subscriptions. Both POST replays returned the existing IDs. The existing catalog endpoint returned 200.
- The SDK transport regression verifies the base URL override and recovers a committed subscription after a lost response while issuing one customer POST and one subscription POST. The full suite still reports the same five Web redirect failures and four legacy PublicApi authentication failures seen before the integration.
