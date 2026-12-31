# Maxio Advanced Billing — integration plan and contract sheet

SDK root below is the plugin-relative `sdk/dotnet/`. All paths in **source** cells are relative to it.

## 1. Scope and sequence

| # | Step | SDK operations |
| --- | --- | --- |
| 0 | Build prep: `global.json` `rollForward: latestMajor`; add a `ProjectReference` to the SDK project in `PublicApi` (path overridable with `MaxioSdkProject`); load `Maxio:*` into PublicApi user-secrets | none |
| 1 | Settings bound from `Maxio:` (`ApiKey`, `Subdomain`, `ProductFamilyHandle`, `BaseUrl`), startup validation, `AddMaxioAdvancedBillingClient` registration | none |
| 2 | Application-side contract (service interface, DTOs, one billing exception type), claim entity in `CatalogContext` + EF configuration + SQL Server migration | none |
| 3 | `GET /api/subscription-plans` — list the configured family's non-archived products, page-capped | `ProductFamilies.ListProductsForProductFamily` |
| 4 | Ensure customer: look up by reference, create only when absent | `Customers.ReadCustomerByReference`, `Customers.CreateCustomer` |
| 5 | `POST /api/subscriptions` — validate plan, claim, ensure customer, check existing, create, settle unknown outcomes, release | step 3 op, step 4 ops, `Customers.ListCustomerSubscriptions`, `Subscriptions.CreateSubscription` |
| 6 | `GET /api/my-subscriptions` — read only; never creates a customer | `Customers.ReadCustomerByReference`, `Customers.ListCustomerSubscriptions` |
| 7 | Endpoints (JWT), caller-safe error mapping | none |
| 8 | Tests with a stubbed `HttpClient`, then live sandbox verification | all of the above |

The metered component seeded on the family is out of scope (no usage reporting was asked for).

### Codebase facts (read in this repo)

| Fact | Consequence |
| --- | --- |
| Endpoint convention: minimal-API `IEndpoint<...>` with `AddRoute`, per-request services as lambda parameters, `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]`. Exemplar: `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` | imitate it; `BaseRequest`/`BaseResponse` carry the correlation id |
| Token carries `ClaimTypes.Name` = the user name **as typed at login** (`IdentityTokenClaimService`, `AuthenticateEndpoint`) | derive the Maxio customer reference from a normalized name (or the stored user's `UserName`), never the raw claim; never from `ApplicationUser.Id`, which the in-memory store regenerates on each restart |
| `ApplicationUser` adds no name fields | first/last name for the customer are derived — decided: mailbox part of the email split on `.`/`_`, last name defaults to `Shopper` (`SubscriptionService.ProfileFor`) |
| `ExceptionMiddleware` writes `exception.Message` for unknown exceptions | SDK exceptions must be translated before they reach it (messages carry call URL and type names) |
| Central package management pins `System.Text.Json` 8.0.3; the SDK needs 10.x | checked at build: the transitive version wins for `PublicApi`, no downgrade error, repo pins unchanged |
| `Infrastructure` is also referenced by `Web` | the SDK reference is in `PublicApi` only, so `Web` does not depend on the plugin |
| `UseSqlServer` path runs migrations; `Web` shares `CatalogContext` | a new entity needs a migration + snapshot update, not only the in-memory model |
| `tests/PublicApiIntegrationTests` boots `Program`; `Program.cs` loads `appsettings.test.json` after user-secrets | startup validation will break these tests where no `Maxio:` values exist; give them obviously fake placeholders and a stubbed handler |
| `dotnet user-secrets set` echoes the value it saves | discard its output when loading from the environment |
| `src/PublicApi/Dockerfile` cannot see a project outside the repo | say so at hand-over, with the machine-local reference |

## 2. CONTRACT SHEET

⚠ Signatures are generated code, verbatim: each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own — never flat arguments.

⚠ Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Namespaces: client/options `MaxioAdvancedBilling` · records `MaxioAdvancedBilling.Models` · enums `MaxioAdvancedBilling.Models.Enums` · unions `MaxioAdvancedBilling.Models.AnyOf` · errors `MaxioAdvancedBilling.Errors` · request records `MaxioAdvancedBilling.Requests.ProductFamilies` / `.Customers` / `.Subscriptions` · `ApiException<T>` family `MaxioAdvancedBilling.Core.Exceptions` · `RawError` `MaxioAdvancedBilling.Core.ErrorResponse` · `RequestOptions` `MaxioAdvancedBilling.Core` · `RetryOptions` `MaxioAdvancedBilling.Core.Configuration` · `BasicAuthCredentials` `MaxioAdvancedBilling.Core.Authentication.Basic` · `ServerEnvironment` `MaxioAdvancedBilling.Servers`.

Every operation also takes `RequestOptions? requestOptions = null, CancellationToken cancellationToken = default` after the request record.

| Operation | Signature (after accessor) | Request record members | Body model fields | Response and fields read | Error case | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies` list products | `ListProductsForProductFamily(ListProductsForProductFamilyRequest request, ...)` | `ProductFamilyId: string, required` (id, or handle prefixed `handle:`); `Page: int = 1`; `PerPage: int = 20` (max 200); `IncludeArchived: bool?` (leave unset) | none | `IReadOnlyList<ProductResponse>`; `ProductResponse.Product (product): Product, required`; `Product`: `Id (id): int?`, `Name (name): string?`, `Handle (handle): string?`, `Description (description): string?`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): IntervalUnit?`, `ArchivedAt (archived_at): DateTimeOffset?`, `RequireCreditCard (require_credit_card): bool?` | **A** `ApiException<ListProductsForProductFamilyError>`; `TryGetString(out string?)` [404]; `TryGetRawError(out RawError?)` | SDK fetches one page only; loop `Page` yourself | `map/operations/ProductFamilies.md`; `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `Models/Product.cs` |
| `client.Customers` read by reference | `ReadCustomerByReference(ReadCustomerByReferenceRequest request, ...)` | `Reference: string, required` | none | `CustomerResponse.Customer (customer): Customer, required`; `Customer`: `Id (id): int?`, `Reference (reference): string?` | **B** `ApiException<RawError>`; absent customer is `StatusCode == NotFound` (verified live); every other status is a failure | none | `map/operations/Customers.md`; `Models/Customer.cs` |
| `client.Customers` create | `CreateCustomer(CreateCustomerOperationRequest request, ...)` | `Body: CreateCustomerRequest?` (set it) | `CreateCustomerRequest.Customer (customer): CreateCustomer, required`; `CreateCustomer`: `FirstName (first_name): string, required`, `LastName (last_name): string, required`, `Email (email): string, required`, `Reference (reference): string?` (send it). All other optional fields left unset | `CustomerResponse.Customer.Id` (`int?`; null is a failure, re-read by reference) | **A** `ApiException<CreateCustomerError>`; `TryGetCustomerErrorResponseModel(out CustomerErrorResponseModel?)` [422]; `TryGetRawError`. `CustomerErrorResponseModel.Errors (errors): ErrorsCustomerErrorResponse?` union: `TryGetCustomerError(out CustomerError?)` (`Customer (customer): string?`), `TryGetListOfString(out IReadOnlyList<string>?)`, `TryGetUnknown(out JsonElement)` | none | `map/operations/Customers.md`; `Models/CreateCustomer.cs`; `Models/AnyOf/ErrorsCustomerErrorResponse.cs`; `Api/Customers.cs` |
| `client.Customers` list subscriptions | `ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, ...)` | `CustomerId: int, required` | none | `IReadOnlyList<SubscriptionResponse>`; `SubscriptionResponse.Subscription (subscription): Subscription?` (skip nulls); `Subscription`: `Id (id): int?`, `State (state): SubscriptionState?`, `Reference (reference): string?`, `Product (product): Product?` (`Handle`, `Name`, `PriceInCents`, `Interval`, `IntervalUnit`), `ProductPriceInCents (product_price_in_cents): long?` (recurring amount of the subscribed product), `Currency (currency): string?`, `NextAssessmentAt (next_assessment_at): DateTimeOffset?`, `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?`, `CreatedAt (created_at): DateTimeOffset?` | **B** `ApiException<RawError>` | none (no page inputs) | `map/operations/Customers.md`; `Models/Subscription.cs` |
| `client.Subscriptions` create | `CreateSubscription(CreateSubscriptionOperationRequest request, ...)` | `Body: CreateSubscriptionRequest?` (set it). No idempotency-key member | `CreateSubscriptionRequest.Subscription (subscription): CreateSubscription, required`; `CreateSubscription` (no member is compiler-required): `ProductHandle (product_handle): string?` (send), `CustomerId (customer_id): int?` (send), `Reference (reference): string?` (send; our own value), `PaymentCollectionMethod (payment_collection_method): CollectionMethod?` (see note). Left out: `ProductId`, `CustomerReference`, `CustomerAttributes`, payment profile / card / bank fields, `Components`, coupons, price point | `SubscriptionResponse.Subscription` (nullable; null = unknown outcome, settle it); same inner fields as the list row | **A** `ApiException<CreateSubscriptionError>`; `TryGetErrorListResponseModel(out ErrorListResponseModel?)` [422], `ErrorListResponseModel.Errors (errors): IReadOnlyList<string>, required`; `TryGetRawError` | none | `map/operations/Subscriptions.md`; `Models/CreateSubscription.cs`; `Errors/CreateSubscriptionError.cs` |

**Payment collection note (verified live).** Without `PaymentCollectionMethod` the sandbox answered 422 "No payment method was on file". The create sends `CollectionMethod.Remittance`, or `CollectionMethod.Invoice` when `client.Sites.ReadSite(...)` reports `Site.RelationshipInvoicingEnabled == false` (`ApiException<RawError>`; `map/operations/Sites.md`, `Models/Site.cs`). The answer is cached for 1 hour (`MaxioBillingGateway.InvoicedCollectionMethodAsync`).

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| the plan handle accepted by `POST /api/subscriptions` must be a non-archived product handle of the configured product family | `CreateSubscription` ← `ListProductsForProductFamily` | in the subscribe service, before the claim and before any write: the same plan-list method that serves `GET /api/subscription-plans`; unknown handle is rejected (if the list was truncated, say the plan could not be verified, not that it does not exist) |
| the `CustomerId` sent must be the one Maxio holds for the caller's own reference; callers never supply a customer id | `CreateSubscription`, `ListCustomerSubscriptions` ← `ReadCustomerByReference` / `CreateCustomer` | in the ensure-customer method, reference built only from the token identity |

### Enum values needed

| Enum | C# member = wire value | Source |
| --- | --- | --- |
| `SubscriptionState` | `Pending`=pending, `FailedToCreate`=failed_to_create, `Trialing`=trialing, `Assessing`=assessing, `Active`=active, `SoftFailure`=soft_failure, `PastDue`=past_due, `Suspended`=suspended, `Canceled`=canceled, `Expired`=expired, `Paused`=paused, `Unpaid`=unpaid, `TrialEnded`=trial_ended, `OnHold`=on_hold, `AwaitingSignup`=awaiting_signup. Doc calls canceled, expired, failed_to_create, on_hold, suspended, trial_ended "End of Life" | `Models/Enums/SubscriptionState.cs` |
| `CollectionMethod` | `Automatic`=automatic, `Remittance`=remittance, `Prepaid`=prepaid, `Invoice`=invoice | `Models/Enums/CollectionMethod.cs` |
| `IntervalUnit` | `Day`=day, `Month`=month | `Models/Enums/IntervalUnit.cs` |

These are open string enums (classes, not C# `enum`s); the wire string is the public `Value` property.

Which existing subscription blocks a new one for the same plan — decided: anything except canceled, expired, failed_to_create, trial_ended (`CustomerSubscription.IsLive`).

### Client construction, auth, servers

| Fact | Value | Source |
| --- | --- | --- |
| Registration | `services.AddMaxioAdvancedBillingClient(options => ...)` returns `IHttpClientBuilder` for the named client `ServiceCollectionExtensions.HttpClientName`; client is a singleton; the callback runs once at first resolve; `HttpClient.Timeout` is set infinite; `Logging.LoggerFactory` is filled from the container | `src/MaxioAdvancedBilling/ServiceCollectionExtensions.cs` |
| Auth | `options.BasicAuth = new BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }` (both members `required`) | `sdk-map.md` Servers & auth |
| Env fallback | a `null` `BasicAuth` is read from `MAXIO_ADVANCED_BILLING_BASIC_AUTH_USERNAME`/`_PASSWORD`; set it in code so `Maxio:ApiKey` is the only source | `README.md` |
| Environment | `ServerEnvironment.Us` (default); `Eu` host is `https://{site}.ebilling.maxio.com` | `sdk-map.md` |
| Site | `options.Server.Production.Us.Site = <Maxio:Subdomain>` (default is the literal `subdomain`) | `src/MaxioAdvancedBilling/Servers/ProductionOptions.cs` |
| Base URL override | when `Maxio:BaseUrl` is non-blank: `options.Server.Production.Us.BaseUrl = <Maxio:BaseUrl>` (a literal URL is used as is; a trailing slash is trimmed) | same; `Core/Models/UrlTemplate.cs` |
| Server group | every operation above is on `Production`; `Ebb` is unused | `sdk-map.md` |
| Options | `options.Retry = new RetryOptions { MaxRetries = ... }`, `options.Timeout` (per attempt, default 100 s); per call `new RequestOptions { MaxRetries = 0 }` | `sdk-map.md`; `Core/RequestOptions.cs` |

## 3. Trap notes

| Step | Hazard | Pointer |
| --- | --- | --- |
| 1 | The singleton client's transport lifetime has a failure mode that only shows after the provider moves hosts | **MUST load maxio-advanced-billing:dotnet-client-initialization** |
| 1 | A blank credential is not the same as a missing one; either can surface only on the first call | **MUST load maxio-advanced-billing:dotnet-authentication** |
| 1 | Which failures resend a `POST` under default retry settings — costs duplicate customers or subscriptions | **MUST load maxio-advanced-billing:dotnet-configuration-resilience** |
| 1 | What `Timeout` actually bounds, and what bounds a whole request that makes several calls | **MUST load maxio-advanced-billing:dotnet-configuration-resilience** |
| 1 | Logging is on without being asked for; some options write customer personal data to logs | **MUST load maxio-advanced-billing:dotnet-configuration-resilience** |
| 3 | A list that is not walked, or walked without a bound, looks complete when it is not, or never ends | **MUST load maxio-advanced-billing:dotnet-configuration-resilience** |
| 3-6 | How request records and body models are passed; a wrong shape or an unset `Body` | **MUST load maxio-advanced-billing:dotnet-calling-endpoints** |
| 3-6 | Nearly every response member is nullable; enums and unions are not C# enums or plain strings | **MUST load maxio-advanced-billing:dotnet-models** |
| 3-7 | Which exception types escape a typed `catch`, including unreadable bodies and no-response failures; a lookup miss confused with an unreadable answer creates a spurious record | **MUST load maxio-advanced-billing:dotnet-error-handling** |
| 4-5 | A failed write may still have landed; this includes your own cancellation or deadline firing mid-write, and the settling re-read must not inherit that dead token | **MUST load maxio-advanced-billing:dotnet-configuration-resilience** |
| 7 | Provider credential or quota failures must not look like the caller's fault; SDK messages must not reach the wire | **MUST load maxio-advanced-billing:dotnet-error-handling** |
| 8 | Where to stub the SDK and how to fail a connection so retry and unknown-outcome paths are really exercised | **MUST load maxio-advanced-billing:dotnet-testing** |

## 4. REQUIRED READING (load all before implementing)

| Skill | Step it governs |
| --- | --- |
| `maxio-advanced-billing:dotnet-client-initialization` | 1 |
| `maxio-advanced-billing:dotnet-authentication` | 1 |
| `maxio-advanced-billing:dotnet-configuration-resilience` | 1, 3, 4, 5 |
| `maxio-advanced-billing:dotnet-calling-endpoints` | 3-6 |
| `maxio-advanced-billing:dotnet-models` | 3-6 |
| `maxio-advanced-billing:dotnet-error-handling` | 3-7 |
| `maxio-advanced-billing:dotnet-testing` | 8 |

Hazard (verbatim): a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Bound from `IConfiguration` section `Maxio`. PublicApi refuses to start when `Maxio:ApiKey` or `Maxio:ProductFamilyHandle` is null/blank, when both `Maxio:Subdomain` and `Maxio:BaseUrl` are blank, or when a non-blank `BaseUrl` is not an absolute http(s) URI (`AddSubscriptionBilling`). The password is the constant `x`. |
| 2 | Secret sourcing and rotation | user-secrets in Development, `Maxio__ApiKey`-style host configuration elsewhere; never in a repo file. Options are built once and held by the singleton: rotation takes effect on restart, which is accepted. |
| 3 | Total timeout budget | 30 s per inbound request, enforced by one deadline token in the billing service for all calls of that request; `options.Timeout` 10 s per attempt. The settle re-read after an ambiguous write gets its own short token (10 s), so the worst case is about 40 s. |
| 4 | Retry, reads and writes | Reads: `MaxRetries = 2`. `CreateCustomer` and `CreateSubscription`: `new RequestOptions { MaxRetries = 0 }`. |
| 5 | Idempotency and ambiguous writes | `CreateCustomer`: no key member; the `Reference` is unique at the provider (operation remarks: one customer per reference), reconcile with `ReadCustomerByReference`. `CreateSubscription`: no key member and no documented uniqueness of `Reference`; app claim plus reconcile with `ListCustomerSubscriptions`. |
| 6 | Observability | Information: subscription created (our reference, Maxio customer id, subscription id), customer created. Warning: provider refusal with operation, status and error strings; unknown outcomes. Error: rejected credentials, unreadable success body, 404 on a configured resource. The error models carry no provider correlation id, so our reference is the correlation value. No email or names logged. |
| 7 | Sensitive data | Requests carry name and email; no card or bank data. `LogRequestBody` and header logging stay off; `LoggerFactory` is the container's (assigned by the DI extension). |
| 8 | Environment selection | Only the `Production` server group. `ServerEnvironment.Us` with `Site` from `Maxio:Subdomain`; `Maxio:BaseUrl`, when set, replaces the base URL verbatim (this is also how an EU-hosted site or a mock is reached). The SDK declares no sandbox environment: test traffic is kept off live systems by pointing these keys at the sandbox site, and automated tests stub the handler. |
| 9 | Duplicate prevention under concurrency | See DUPLICATE CLAIMS. One per-user claim row in `CatalogContext` with the key as primary key, with an expiry (longer than the budget, e.g. 2 min) so a crashed request cannot lock the user out. |
| 10 | Partial results | Plan list: `PerPage = 200`, stop on a short page, cap 10 pages; the response carries an `IsTruncated` flag set when the cap is hit. |
| 11 | Unknown outcomes | See UNKNOWN OUTCOMES. Applies to connection failure, timeout, cancellation, 5xx, unreadable 2xx and a null `Subscription` on a write. Unresolved outcomes keep the claim in an unknown state, returned to the caller as "pending, not failed"; the next subscribe for that user re-reads first and only releases when the provider still shows nothing after the expiry. |
| 12 | Missing local records | No local customer or subscription mapping is required: every read starts from the reference derived from the token. `GET /api/my-subscriptions` with no customer at Maxio (404 on the reference) returns an empty list. A missing claim row is harmless because the provider list is re-read before any create. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `CatalogContext` `SubscriptionClaims`, key = user's customer reference | primary-key refusal on inserting the second claim row | `SubscriptionClaimStore.TryAcquireAsync` `catch (DbUpdateException or ArgumentException)`; `SubscriptionService` answers 409 | `SubscriptionClaimStore.TryAcquireAsync` (claim), then `MaxioBillingGateway.CreateCustomerAsync` |
| `CreateSubscription` | same table, same per-user key (held across both writes; records plan handle and sent `Reference`) | primary-key refusal on inserting the second claim row | same `catch` | `SubscriptionClaimStore.TryAcquireAsync` (claim), then `MaxioBillingGateway.CreateSubscriptionAsync` |

Order: claim → SDK call(s) → record/release. Release the claim when the provider refuses and after success (the provider list, read under the claim, then answers a repeat click with the existing subscription). Keep it only while the outcome is unknown.

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` | 10 pages of 200 | `IsTruncated = true` on the plan-list result and response DTO | `MaxioBillingGateway.ListPlansAsync` |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference` | the customer `Reference` derived from the user name | `SubscriptionService.CreateCustomerAsync` `catch`; unresolved → `CustomerUnconfirmed` claim, re-read by the next request | `SubscriptionEndpointsTest.SettlesALostCustomerReply`, `CanBeRetriedAfterTheCustomerWriteNeverLanded` |
| `CreateSubscription` | `ListCustomerSubscriptions` | the sent `Reference` (fallback: same product handle in a live state) | `SubscriptionService.EnsureSubscriptionAsync` `catch` → `TryFindWrittenAsync`; unresolved → `SubscriptionUnconfirmed` claim, settled by `SettleHeldClaimAsync` | `SubscriptionEndpointsTest.SettlesALostSubscriptionReplyWithoutResending`, `ReportsPendingAndDoesNotResendWhileTheOutcomeIsUnknown` |

A 422 from `CreateCustomer` on a repeat reference is settled the same way: re-read by reference and continue if found.

## 6. Assumptions and Blockers

**Blockers:** none.

**Assumptions** (headless run; decided here, open to override in code):

1. The configured site is US-hosted; only the four mandated `Maxio:` keys are bound. `MAXIO_ENVIRONMENT` is not mapped to a setting; an EU site is reached through `Maxio:BaseUrl`.
2. `Maxio:ProductFamilyHandle` is a bare handle; code adds the `handle:` prefix.
3. `POST /api/subscriptions` takes a required plan handle in the body; no default plan is hard-coded, since the build must run against another catalog. Decided: `planHandle`; response `{ result, message, subscription }` (`CreateSubscriptionEndpoint`).
4. One blocking subscription per user per plan; a repeat subscribe returns the existing one (200) rather than creating; a different plan is allowed. Implemented in `SubscriptionService.EnsureSubscriptionAsync`.
5. Customer reference = a stable prefix plus the normalized user name. Deployments sharing one Maxio site share customers for the same user name. Prefix `eshop-user-`, lower-cased (`SubscriptionService.CustomerReference`).
6. Customer first/last name are derived from the email mailbox (`SubscriptionService.ProfileFor`).
7. Next billing date = `NextAssessmentAt`, falling back to `CurrentPeriodEndsAt`; price = `ProductPriceInCents`, falling back to `Product.PriceInCents`; no next billing date for ended subscriptions (`MaxioBillingGateway.Map`).
8. HTTP mapping: unknown plan 400; claim in progress 409; provider 422 → 422 with its messages; provider 401/403 and other failures 502; 429/unreachable 503; other provider 4xx → 422; unresolved subscription write → 202 pending, unresolved customer write → 503 (`ExceptionMiddleware.StatusFor`, `CreateSubscriptionEndpoint`).
9. Placement: interfaces, orchestration (`SubscriptionService`) and claim entity in `ApplicationCore`; claim store in `Infrastructure`; SDK adapter (`Billing/MaxioBillingGateway`) in `PublicApi`, the only project that takes the SDK reference.
10. The in-memory database drops claims on restart; duplicate safety then rests on the provider re-read by reference.
