# Maxio Advanced Billing plan: Subscribe flow for eShopOnWeb

Source paths are relative to the SDK root, `sdk/dotnet/` in the maxio-advanced-billing plugin. `M/` = `src/MaxioAdvancedBilling/Models/`, `R/` = `src/MaxioAdvancedBilling/Requests/`, `map/` = `map/operations/`.

## 1. Scope & sequence

| # | Step | Where (exemplar to imitate) | Operations |
| --- | --- | --- | --- |
| 1 | Reference the SDK project from `src/Infrastructure` (`dotnet add reference`, per `dotnet-getting-started`); do not copy the source. No version edits needed in `Directory.Packages.props` | `src/Infrastructure/Infrastructure.csproj` | none |
| 2 | Settings type bound to `Maxio:` (`ApiKey`, `Subdomain`, `ProductFamilyHandle`, `BaseUrl`), validated at host start; client registration in a **new** Infrastructure extension method called only from `src/PublicApi/Program.cs` | not `src/Infrastructure/Dependencies.cs`: `src/Web` calls that too, and Web must keep starting without Maxio settings | none |
| 3 | Port `ISubscriptionBillingGateway` (plans, customer, subscriptions) and provider-neutral models/exceptions in `src/ApplicationCore`; no SDK type crosses it | `src/ApplicationCore/Interfaces/IOrderService.cs`, `src/ApplicationCore/Exceptions/DuplicateException.cs` | none |
| 4 | Gateway: list plans | adapter in `src/Infrastructure` | `ListProductsForProductFamily` |
| 5 | Gateway: ensure customer = look up by reference, create on a true 404, re-read on refusal/unknown | same | `ReadCustomerByReference`, `CreateCustomer` |
| 6 | Gateway: list a customer's subscriptions, find one by reference | same | `ListCustomerSubscriptions`, `FindSubscription` |
| 7 | Gateway: create subscription | same | `CreateSubscription` |
| 8 | Claim entity + EF configuration + `DbSet` on `CatalogContext` + migration; claim-store port in ApplicationCore, implementation in Infrastructure (it has to catch EF exceptions) | `src/Infrastructure/Data/Config/BasketConfiguration.cs`, `src/Infrastructure/Data/Migrations/` | none |
| 9 | `SubscriptionService.SubscribeAsync` in ApplicationCore: validate plan, **claim**, check Maxio for a live subscription, ensure customer, create, **record** | `src/ApplicationCore/Services/OrderService.cs` | 4 to 7 |
| 10 | `SubscriptionService.GetMySubscriptionsAsync`: always read from Maxio, never from the claim table | same | 5 (lookup only), 6 |
| 11 | Endpoints `GET api/subscription-plans`, `POST api/subscriptions`, `GET api/my-subscriptions`, each `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]` (`AddIdentity` leaves cookies as the default scheme). User name = `ClaimTypes.Name` | `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` | none |
| 12 | Error mapping: new exception arms in the middleware | `src/PublicApi/Middleware/ExceptionMiddleware.cs` (its default arm echoes `exception.Message`, so no SDK exception may reach it) | none |
| 13 | Tests, then sandbox self-verification of every `UNVERIFIED` row | `tests/UnitTests`, `tests/PublicApiIntegrationTests` | all |

The metered component `api-call` is not part of the Subscribe flow; nothing calls a component operation.

## 2. CONTRACT SHEET

> **WARNING: signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.**
>
> **WARNING: every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.**

All parameters after `request` are identical on every row: `MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default`. All rows: auth `options.BasicAuth`, server group `Production`. Every operation also has an `{Operation}AsResult` sibling.

### Operations

| Property and signature | Request record + members | Body model + fields | Response envelope + fields read | Error case | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies` · `Task<IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>> ListProductsForProductFamily(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest request, …)` · GET `/product_families/{product_family_id}/products.json` | `ProductFamilyId: string`, **required**: "either the product family's id or its handle prefixed with `handle:`", so pass `$"handle:{ProductFamilyHandle}"`; `Page: int` = 1; `PerPage: int` = 20, max 200; `IncludeArchived: bool?`. Left out: `Filter`, `Include`, the date filters | none | Bare list; each item `.Product` (`product`, required) then `Product` fields below | **A** `MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError`: `TryGetString(out string?)` [404], `TryGetRawError(out RawError?)` [other]. The 404 body is parsed as a JSON string | Manual `Page`/`PerPage`; no SDK helper | `map/ProductFamilies.md`; `R/ProductFamilies/ListProductsForProductFamilyRequest.cs` |
| `client.Customers` · `Task<MaxioAdvancedBilling.Models.CustomerResponse> ReadCustomerByReference(MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest request, …)` · GET `/customers/lookup.json?reference=` | `Reference: string`, **required** | none | `.Customer` (`customer`, required) then `Id (id): int?`, `Reference (reference): string?` | **B** `RawError`. Not-found status is not declared: see U1 | none | `map/Customers.md`; `M/Customer.cs` |
| `client.Customers` · `Task<MaxioAdvancedBilling.Models.CustomerResponse> CreateCustomer(MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest request, …)` · POST `/customers.json` | `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?` (send it although nullable). No key member | `CreateCustomerRequest.Customer (customer): MaxioAdvancedBilling.Models.CreateCustomer`, required, with `FirstName (first_name): string` **required**, `LastName (last_name): string` **required**, `Email (email): string` **required**, `Reference (reference): string?` (always send). Left out: address, tax, locale, VAT fields | `.Customer` as above | **A** `MaxioAdvancedBilling.Errors.CreateCustomerError`: `TryGetCustomerErrorResponseModel(out CustomerErrorResponseModel?)` [422], `TryGetRawError` [other]. Payload `Errors (errors): MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse?` with `TryGetCustomerError` (`Customer (customer): string?`), `TryGetListOfString`, `TryGetUnknown(out JsonElement)` | none | `map/Customers.md`; `M/CreateCustomer.cs`; `src/MaxioAdvancedBilling/Api/Customers.cs` |
| `client.Customers` · `Task<IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>> ListCustomerSubscriptions(MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest request, …)` · GET `/customers/{customer_id}/subscriptions.json` | `CustomerId: int`, **required**, numeric only: take it from the customer lookup at run time | none | Bare list; each item `.Subscription` (`subscription`, **nullable**) then `Subscription` fields below | **B** `RawError` | none offered; docs: "Lists all subscriptions that belong to a customer" | `map/Customers.md`; `src/MaxioAdvancedBilling/Api/Customers.cs` |
| `client.Subscriptions` · `Task<MaxioAdvancedBilling.Models.SubscriptionResponse> FindSubscription(MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest request, …)` · GET `/subscriptions/lookup.json?reference=` | `Reference: string?` (nullable, but never call it without one) | none | `.Subscription` (nullable) | **A** `MaxioAdvancedBilling.Errors.FindSubscriptionError`: `TryGetNoContent(out RawError?)` [404 = no such reference], `TryGetRawError` [other] | none | `map/Subscriptions.md`; `R/Subscriptions/FindSubscriptionRequest.cs` |
| `client.Subscriptions` · `Task<MaxioAdvancedBilling.Models.SubscriptionResponse> CreateSubscription(MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest request, …)` · POST `/subscriptions.json` | `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?` (send it). No key member | `CreateSubscriptionRequest.Subscription (subscription): MaxioAdvancedBilling.Models.CreateSubscription`; fields in the next table | `.Subscription` (nullable) then fields below | **A** `MaxioAdvancedBilling.Errors.CreateSubscriptionError`: `TryGetErrorListResponseModel(out ErrorListResponseModel?)` [422], `TryGetRawError` [other]. Payload `Errors (errors): IReadOnlyList<string>` required. A 3DS challenge is also a 422; not expected without a card | none | `map/Subscriptions.md`; `M/CreateSubscription.cs`; `src/MaxioAdvancedBilling/Api/Subscriptions.cs` |

Handle vs numeric id, elsewhere: `ReadProductFamily` documents `handle:my-family` in its prose but its request member is `Id: int`, so this SDK cannot send a handle there. Do not use it. `CreateSubscription.ProductHandle` takes the bare handle, no prefix. (`map/ProductFamilies.md`, `R/ProductFamilies/ReadProductFamilyRequest.cs`)

### `CreateSubscription` body fields

The model marks nothing `required`; the prose does.

| Field (wire): type | Send? | Why | Source |
| --- | --- | --- | --- |
| `ProductHandle (product_handle): string?` | yes | "Required, unless a `product_id` is given instead." | `M/CreateSubscription.cs` |
| `CustomerId (customer_id): int?` | yes, from step 5 | One of `customer_id`, `customer_reference`, `customer_attributes` is required | same |
| `Reference (reference): string?` | yes, always | "The reference value (provided by your app) for the subscription itself"; the only way to find an unknown outcome | same |
| `PaymentCollectionMethod (payment_collection_method): MaxioAdvancedBilling.Models.Enums.CollectionMethod?` | `CollectionMethod.Remittance` | See U3 and Assumption 3. Current Relationship Invoicing accepts `remittance`, `automatic`, `prepaid`; legacy Statements accepts `invoice`, `automatic` | same |
| `CustomerReference`, `CustomerAttributes` | no | Alternatives to `customer_id`. `CustomerAttributes` would create a customer inside the subscription write and hide it from the customer step | same |
| `PaymentProfileId`, `PaymentProfileAttributes`, `CreditCardAttributes`, `BankAccountAttributes`, `AgreementAcceptance` | no | No card captured. "Payment information may be required … depending on the options for the Product" | same |
| `NextBillingAt`, `InitialBillingAt`, `DeferSignup` | no | They postpone the first charge or change the initial state | same |

`DeferSignup` and `DunningCommunicationDelayEnabled` default to `false` and are always serialized: expect them in a request-body assertion.

### Response fields read

| Model | Field (wire): type | Use | Source |
| --- | --- | --- | --- |
| `MaxioAdvancedBilling.Models.Product` | `Handle (handle): string?`, `Name (name): string?`, `Description (description): string?` | plan identity; a product with no handle is not sellable, skip it | `M/Product.cs` |
| | `PriceInCents (price_in_cents): long?` | integer cents; divide by 100m. No currency on this model | same |
| | `Interval (interval): int?`, `IntervalUnit (interval_unit): MaxioAdvancedBilling.Models.Enums.IntervalUnit?` | "every N day/month" | same |
| | `ArchivedAt (archived_at): DateTimeOffset?`, `RequireCreditCard (require_credit_card): bool?` | exclude archived; flag plans that need a card | same |
| | `ProductFamily (product_family): MaxioAdvancedBilling.Models.ProductFamily?` then `Handle (handle): string?` | is this subscription in the configured family | `M/ProductFamily.cs` |
| `MaxioAdvancedBilling.Models.Subscription` | `Id (id): int?`, `Reference (reference): string?`, `State (state): MaxioAdvancedBilling.Models.Enums.SubscriptionState?` | identity, state | `M/Subscription.cs` |
| | `Product (product): Product?` | plan handle/name; documented as null for component-only subscriptions | same |
| | `ProductPriceInCents (product_price_in_cents): long?` | the price this subscription pays; may differ from the product's current price. Fall back to `Product.PriceInCents` | same |
| | `NextAssessmentAt (next_assessment_at): DateTimeOffset?` | next billing date: "when capture of payment will be tried or retried" | same |
| | `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?` | fallback for the above | same |
| | `Currency (currency): string?`, `CancelAtEndOfPeriod (cancel_at_end_of_period): bool?`, `Customer (customer): Customer?` | display; ownership check after `FindSubscription` | same |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The plan handle a caller posts must be one this application offers: a non-archived product with that exact handle returned for the configured family | `CreateSubscription` ← `ListProductsForProductFamily` | `SubscriptionService.SubscribeAsync`, before the claim and before `CreateSubscription`; an unknown handle is a 400. It sends the listed product's handle, not the caller's text. If the list was cut short and the handle is absent, that is a 502, not a 400 |

The caller supplies nothing else: the customer id and both references come from the token and from Maxio.

### Enums

Open string enums, not C# enums: `.Value` is the wire string, and a value the SDK does not declare still deserializes. Namespace `MaxioAdvancedBilling.Models.Enums`.

| Enum | Members (wire) | Source |
| --- | --- | --- |
| `SubscriptionState` | `Pending` (pending), `FailedToCreate` (failed_to_create), `Trialing` (trialing), `Assessing` (assessing), `Active` (active), `SoftFailure` (soft_failure), `PastDue` (past_due), `Suspended` (suspended), `Canceled` (canceled), `Expired` (expired), `Paused` (paused), `Unpaid` (unpaid), `TrialEnded` (trial_ended), `OnHold` (on_hold), `AwaitingSignup` (awaiting_signup) | `M/Enums/SubscriptionState.cs` |
| `CollectionMethod` | `Automatic` (automatic), `Remittance` (remittance), `Prepaid` (prepaid), `Invoice` (invoice) | `M/Enums/CollectionMethod.cs` |
| `IntervalUnit` | `Day` (day), `Month` (month) | `M/Enums/IntervalUnit.cs` |

**Ended** (does not block a new subscription): `Canceled`, `Expired`, `FailedToCreate`, `TrialEnded`. **Everything else blocks**, including null and undeclared values. `OnHold` and `Suspended` are listed under "End of Life" but the same prose says they return to active, so they block.

### Client, auth, servers

| Fact | Value | Source |
| --- | --- | --- |
| Registration | `services.AddMaxioAdvancedBillingClient(Action<MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions>?)` returns `IHttpClientBuilder`; registers the client as a singleton | `src/MaxioAdvancedBilling/ServiceCollectionExtensions.cs` |
| Credential | `options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }`. The password is the literal `x`, documented, not a secret | `sdk-map.md` *Servers & auth* |
| Environment | `options.Environment = MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (the default) | same |
| Custom subdomain | `options.Server.Production.Us.Site = <Maxio:Subdomain>`; template `https://{site}.chargify.com`; default value is the literal `subdomain`, so an unset one calls a stranger's host | `src/MaxioAdvancedBilling/Servers/ProductionOptions.cs` |
| Verbatim base URL | `options.Server.Production.Us.BaseUrl = <Maxio:BaseUrl>`. Used as given, a path prefix included; the SDK only trims a trailing `/` and replaces a literal `{site}` if the text contains one. `Site` is then unused | same; `src/MaxioAdvancedBilling/Core/Models/UrlTemplate.cs` |
| Wire encoding | The `handle:` prefix goes out as `handle%3A…` in the path; references are percent-encoded in the query. Match the encoded or the unescaped form in stubs | confirmed against a stub handler |

### Uniqueness of references, and UNVERIFIED items

| # | Point | What the source says | Defensive directive | Source |
| --- | --- | --- | --- | --- |
| R1 | Customer `reference` | "The `reference` value must be unique"; "you can only create one customer for a given reference value" | On any `CreateCustomer` 422, re-read by reference and use that customer if found; do not match on message text | `src/MaxioAdvancedBilling/Api/Customers.cs` |
| U1 | `ReadCustomerByReference` when missing | Case B, no status declared | Only HTTP 404 means "no customer". Every other failure, and an unreadable body, is an error and never leads to a create | Verified live: 404 |
| U2 | Subscription `reference` uniqueness | Nothing says a second subscription with the same reference is refused | Never rely on Maxio to refuse it; the local claim does that. On a 422, run `FindSubscription` once and adopt the result if it belongs to this customer. A reference is never reused after its subscription has ended | `UNVERIFIED` |
| U3 | `remittance` with no payment profile; resulting `state` | Accepted values are documented, the outcome is not | Return whatever `state` Maxio sends; never assume `active`. Verify in the sandbox first; a 422 there reopens Assumption 3 | Verified live: accepted, `state` = `active` |
| U4 | Reference length limit | None stated | Keep references under 64 characters, `[a-z0-9-]` only | Verified live: 49 characters accepted |
| U5 | `product_family` nested inside `subscription.product` | Declared nullable | A null family counts as blocking in the duplicate check and is still shown in my-subscriptions | `UNVERIFIED` (either value is handled) |

### References and claim key

| Value | Derivation | Source |
| --- | --- | --- |
| Customer reference = claim key | `eshop-` + first 32 hex characters of SHA-256 of the upper-invariant, trimmed user name. **Not** the Identity user id: with the in-memory store the seed creates new ids on every restart, which would orphan the Maxio customer | Decided: `BillingReferences.ForCustomer` |
| Subscription reference | `{customer reference}-{first 8 hex of SHA-256 of family handle/plan handle}-{n}`; `n` = 1 + the highest `n` already used by this customer at Maxio for that plan, read after the claim is held. Two attempts at the same purchase compute the same value; a re-subscribe after cancellation gets a new one | Decided: `BillingReferences.ForNextSubscription` |
| `FirstName` / `LastName` / `Email` | The shop stores no names. Email from the Identity user, else the user name; first name = local part; last name = `Shopper`. A shopper with neither an account email nor an email as user name gets a 422 | Decided: `SubscriptionService.DescribeCustomerAsync` |

## 3. Trap notes

| Step | Hazard |
| --- | --- |
| 2 | The registered client is a process-lifetime singleton with consequences for DNS and transport that the registration call does not show. **MUST load `maxio-advanced-billing:dotnet-client-initialization`** |
| 2 | A missing or blank key is not noticed when the client is built; the failure appears on a shopper's request. **MUST load `maxio-advanced-billing:dotnet-authentication`** |
| 2 | Two different settings are called "Timeout", and neither bounds what the name suggests; the default would hold a shopper's request far too long. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 4 | The product list is one page per call; a loop that stops only when Maxio says so, or that stops early without saying so, returns a wrong catalog. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 4 to 7 | The argument after the request record is not the cancellation token; passing it positionally does not do what it looks like. **MUST load `maxio-advanced-billing:dotnet-calling-endpoints`** |
| 4, 6 | Enum-typed fields are not C# enums; the obvious `switch`, and assuming every value is known, both fail. **MUST load `maxio-advanced-billing:dotnet-models`** |
| 4 to 7 | Annotations such as `[Maximum(200)]` and nullable members look like guarantees and are not. **MUST load `maxio-advanced-billing:dotnet-models`** |
| 5, 6 | A lookup gates a create here: reading "I could not understand the answer" as "not found" creates a duplicate. **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| 5, 7 | Some statuses are resent even on a POST, so a write can reach Maxio twice from one call. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 5, 7 | A dropped connection, an expired attempt and your own expired budget surface as different exception families, and each can hide a write that landed. **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| 12 | Passing Maxio's status or an SDK message straight through tells the shopper the wrong thing and leaks internals. **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| 13 | Reading a captured request's body after the call, and assuming a stubbed status proves the connection-failure path, both give misleading tests. **MUST load `maxio-advanced-billing:dotnet-testing`** |

Repository traps (facts from this codebase):

- A duplicate primary key raises `Microsoft.EntityFrameworkCore.DbUpdateException` on SQL Server but a bare `System.ArgumentException` from the in-memory provider (checked with EF Core InMemory 8.0.2). The claim store must catch both, narrowly, around that one save; for SQL Server only errors 2627/2601 count as "already claimed".
- After that failed save the claim entity is still tracked as `Added` in the scoped `CatalogContext`; detach it or the next save fails again.
- `src/PublicApi/Program.cs` is started by `tests/PublicApiIntegrationTests` (environment Development, so user-secrets load) and by `tests/FunctionalTests/PublicApi/ApiTestFixture.cs` (environment `Testing`, no secrets). Startup validation breaks both unless each supplies obviously fake `Maxio:` values, and both must point at a stub transport so no test reaches the sandbox. `Program.cs` adds environment variables last, so a `Maxio__*` variable beats `appsettings.test.json`.
- User-secrets load only in Development. `src/PublicApi/PublicApi.csproj` already has a `UserSecretsId`.

## 4. REQUIRED READING (load all before implementation starts)

| Skill | Governs |
| --- | --- |
| `maxio-advanced-billing:dotnet-client-initialization` | step 2 |
| `maxio-advanced-billing:dotnet-authentication` | step 2 |
| `maxio-advanced-billing:dotnet-configuration-resilience` | steps 2, 4, 5, 7, 9 |
| `maxio-advanced-billing:dotnet-calling-endpoints` | steps 4 to 7 |
| `maxio-advanced-billing:dotnet-models` | steps 4 to 7 |
| `maxio-advanced-billing:dotnet-error-handling` | steps 4 to 7, 9, 12 |
| `maxio-advanced-billing:dotnet-testing` | step 13 |

Hazard row: a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | **Credential fail-fast** | Bound from `IConfiguration` section `Maxio:` in PublicApi with validate-on-start. The host refuses to start, naming the key and never its value, when: `Maxio:ApiKey` is blank; `Maxio:ProductFamilyHandle` is blank; `Maxio:BaseUrl` is blank **and** `Maxio:Subdomain` is blank or not a single host label; `Maxio:BaseUrl` is set but is not an absolute http/https URI. The Basic password is the constant `x`. `BasicAuth` is always set in code, so the SDK's own environment variables never apply. |
| 2 | **Secret sourcing & rotation** | .NET user-secrets in development, the host's configuration provider elsewhere; never a repository file. Options are built once and held in the singleton, so a rotated key needs a restart. Accepted. |
| 3 | **Total timeout budget** | Caller's ceiling: 15 s for each GET; for POST 45 s of work (waiting for a claim included) plus at most 10 s to settle an unknown outcome = 55 s. Enforced by `SubscriptionService.WithinAsync` and `SubscribeAsync`; settlement by `MaxioBillingGateway.SettleAsync`. Per attempt: `Timeout` = 10 s, and 20 s on `CreateSubscription`. GETs also stop when the caller disconnects. Once a claim is held the POST does not, so an abandoned request still finishes and records its result. |
| 4 | **Retry decision** | Reads: `MaxRetries` = 2, `Delay` = 500 ms on the client. `CreateCustomer` and `CreateSubscription`: `new RequestOptions { MaxRetries = 0 }` on the call. |
| 5 | **Idempotency & ambiguous writes** | Neither write has a key member on its request record, so neither has a provider key; the injected `Idempotency-Key` header is not one. `CreateCustomer`: reconcile by `ReadCustomerByReference` (reference documented unique). `CreateSubscription`: reconcile by `FindSubscription` with the deterministic reference, guarded by the local claim. |
| 6 | **Observability** | SDK request/response lines through the host's `ILoggerFactory` (Information, Warning on failure). Own logs: Information for claim taken, customer created, subscription created/adopted, claim released; Warning for refusal and unknown outcome; Error for auth or unreadable responses. They carry the claim key, subscription reference, Maxio ids and HTTP status where they apply. The in-scope error models declare no correlation id, so none is claimed. |
| 7 | **Sensitive data** | `CreateCustomer` carries name and email. `LogRequestBody`, `LogRequestHeaders`, `LogResponseHeaders` stay false; `LoggerFactory` is filled from the host by `AddMaxioAdvancedBillingClient`, which also disables the SDK's log environment variable. JSON bodies only, no form bodies, so no deny-list change. No card data in scope. User name and email are not written to our own logs; the hashed claim key is. |
| 8 | **Environment selection** | Only server group `Production` is used; `Ebb` (events) is not. `ServerEnvironment.Us` always; each deployment sets `Maxio:Subdomain`, or `Maxio:BaseUrl` to override the whole address (also the route for an EU-hosted site, `https://<site>.ebilling.maxio.com`). The SDK declares no sandbox environment: test and live differ only by site subdomain and key, so nothing defaults and a missing subdomain stops startup. Automated tests use a stub transport. |
| 9 | **Duplicate prevention under concurrency** | See **DUPLICATE CLAIMS**. Store: `CatalogContext`. |
| 10 | **Partial results** | Plans list: `IsTruncated` on the plan-list result, carried to the response body. See **PAGED READS**. |
| 11 | **Unknown outcomes** | Unknown = `SdkConnectionException` (with `SdkTimeoutException`), our own deadline expiring during the write, a 408 or any 5xx, or an unreadable 2xx. Each is settled in the write's own `catch` with a fresh 10 s deadline. If still not found, the claim becomes `Unknown` and the caller gets 503 "not confirmed yet", never "failed". See **UNKNOWN OUTCOMES**. |
| 12 | **Missing local records** | `GET api/my-subscriptions` never reads the claim table: it finds the customer by the derived reference, then lists that customer's subscriptions. `POST` with no local claim (after a restart) takes the claim, then checks Maxio for a live subscription before creating. A 404 on the customer is the only "none"; any other failure is an error, not an empty list. |

### DUPLICATE CLAIMS

Both writes run under one claim per user, taken before the first of them. Claim row: key (primary key), attempt id (EF concurrency token), status `InProgress`/`Unknown`/`Completed`, plan handle, subscription reference, Maxio customer and subscription ids, claimed-at.

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `SubscriptionClaims` table in `CatalogContext`, key = customer reference | Primary key on insert (SQL Server and in-memory); concurrency token on takeover of an ended, unknown or expired claim | `catch` around the insert in the claim store: `DbUpdateException` (2627/2601) and in-memory `ArgumentException`; `DbUpdateConcurrencyException` on takeover | claim: `SubscriptionClaimStore.TryClaimAsync` (called by `SubscriptionService.ClaimAsync`); SDK call: `MaxioBillingGateway.CreateCustomerAsync` |
| `CreateSubscription` | Same row, same key, still held | Same | Same | claim: `SubscriptionClaimStore.TryClaimAsync`, then `SubscriptionClaimStore.RecordReferenceAsync` re-checks it is still held; SDK call: `MaxioBillingGateway.CreateSubscriptionAsync` |

The claim row works as a lease, and whoever holds it decides from what Maxio says, never from the row:

| Existing claim | Action (`SubscriptionService.ClaimAsync`, `SubscribeWithClaimAsync`) |
| --- | --- |
| `Completed` | take over with the concurrency token; a live subscription to the plan at Maxio is returned (200), otherwise one is created under the next reference |
| `InProgress`, younger than 2 minutes | poll for at most 15 s until it can be taken over, then as above; else 409 "already being processed" |
| `Unknown`, or `InProgress` older than 2 minutes | take over and re-read Maxio, by the stored reference too: found = settled, continue as above; not found and younger than 2 minutes = `Unknown` again and 503; not found and older = resend the **same** reference |

Release (delete the row, only if the attempt id is still ours) when Maxio definitely refuses the write or a read before the write fails. Never release on an unknown outcome. The 2-minute lease must stay above the 55 s ceiling in row 3.

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` | `PerPage` = 200, at most 10 pages; stops at the first page with fewer than 200 items; the GET deadline | `IsTruncated` = true on the gateway's plan-list result and on the `GET api/subscription-plans` response | `MaxioBillingGateway.ListPlansAsync`, copied by `SubscriptionPlanListEndpoint.HandleAsync` |

`ListCustomerSubscriptions` takes no page input and is documented to return all, so it has no row.

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference` | customer reference | `MaxioBillingGateway.CreateCustomerAsync` catch, via `SettleAsync` | `MaxioBillingGatewayTests.CustomerThatLandedIsFoundWithoutSendingItAgain` |
| `CreateSubscription` | `FindSubscription`; if it is not found, `ListCustomerSubscriptions` matched on `Reference` | subscription reference | `MaxioBillingGateway.CreateSubscriptionAsync` catch, via `SettleAsync`; if still not found, `SubscriptionService.SettleFailedClaimAsync` stores `OutcomeUnknown` and the next `SubscribeAsync` settles it | `MaxioBillingGatewayTests.SubscriptionThatLandedIsFoundWithoutSendingItAgain` and `SubscriptionThatCannotBeFoundHasUnknownOutcome`; `SubscriptionEndpointsTest.SettlesUnknownOutcomeOnLaterRequestWithoutSendingAgain` |

Each test lets the stub accept the POST and then throw, and asserts: one POST sent, the re-read ran, the caller got the created record. A second case where the re-read finds nothing asserts the `Unknown` state and that the next request settles it without a second subscription.

## 6. Assumptions & Blockers

**Blockers:** none.

**Assumptions**

1. **One live subscription per user and plan.** Posting the same plan again returns the existing one (200; the first is 201). A different plan is a separate subscription (201): the request does not ask for plans to exclude each other, and refusing would leave the shopper no way to change plan. The claim is still per user, so the two never write at the same time. Decided: `SubscriptionService.SubscribeWithClaimAsync`, `SubscriptionService.IsFor`
2. **The caller must name the plan; a missing plan handle is a 400.** `eshop-pro` is described as the default target, but a default in code would break on another catalog and the request allows exactly four settings. Decided: `SubscriptionService.SubscribeAsync`
3. **`payment_collection_method` = `remittance`** (invoice the customer), because no card is on file and the field's documentation says an uncollectable initial charge prevents creation. This assumes Relationship Invoicing, which the SDK calls current. A legacy Statements site would need `invoice`; `client.Sites.ReadSite()` returns `Site.RelationshipInvoicingEnabled (relationship_invoicing_enabled): bool?` if that has to be detected. Confirmed in the sandbox (U3). Decided: `MaxioBillingGateway.CreateSubscriptionAsync`
4. **The user name identifies the shopper**, because it is the only identity in the token and it survives a restart. Renaming a user would detach them from their Maxio customer. Two deployments sharing one Maxio site and the same user names would share customers.
5. **All three endpoints require a token**, including the plan list. Status mapping: unknown plan 400; Maxio 422 on create 422; Maxio 401/403, 404 on the family, unreadable or unreachable 502; 429 or unknown outcome 503; request already in progress 409. Decided: the `[Authorize]` attributes in `src/PublicApi/SubscriptionEndpoints/` and `ExceptionMiddleware.HandleExceptionAsync`
6. **`MAXIO_ENVIRONMENT` is not read.** It is not one of the four keys; US is the SDK default and `Maxio:BaseUrl` covers any other host.
7. **The SDK reference is a path into this machine's plugin folder.** A clone without the plugin, CI, and `src/PublicApi/Dockerfile` cannot build until it is re-pointed. Say so at hand-over. Restore and build of the SDK beside this repository's pinned package versions on `net8.0` was checked in a throwaway project and works, including under `DOTNET_ROLL_FORWARD=Major`.
8. **In-memory runs have a narrow gap after a restart:** if the process dies between sending `CreateSubscription` and Maxio storing it, the claim is gone and only the re-read at Maxio protects the next request. SQL Server keeps the claim.
