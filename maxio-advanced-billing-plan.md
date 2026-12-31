# Maxio Advanced Billing plan: recurring subscriptions on eShopOnWeb PublicApi

SDK source: `sdk/dotnet/` in the maxio-advanced-billing plugin. Every source path below is relative to that SDK root. "P/" abbreviates `src/MaxioAdvancedBilling/`.

## 1. Scope & sequence

| # | Step | SDK operations | Exemplar to imitate |
| --- | --- | --- | --- |
| 1 | Reference the SDK project from `src/Infrastructure/Infrastructure.csproj` (never from ApplicationCore, see §3 T1). | none | `src/Infrastructure/Infrastructure.csproj` |
| 2 | Settings type bound from `Maxio:` (`ApiKey`, `Subdomain`, `ProductFamilyHandle`, `BaseUrl`), validated on host start; SDK client registration. Supply placeholder values to both PublicApi test hosts (§3 T3). | client construction | `src/PublicApi/Program.cs`, `src/Infrastructure/Dependencies.cs` |
| 3 | ApplicationCore: billing gateway interface, result records, billing exception carrying a caller-safe kind + status, claim entity + claim-store interface, subscription service. No SDK type crosses this boundary. | none | `src/ApplicationCore/Interfaces/IBasketService.cs`, `src/ApplicationCore/Services/OrderService.cs` |
| 4 | Infrastructure: claim row in `CatalogContext` (string primary key), configuration, migration, claim store. | none | `src/Infrastructure/Data/Config/BasketConfiguration.cs`, `src/Infrastructure/Data/Migrations/` |
| 5 | Infrastructure: Maxio gateway (only class touching the SDK) with one shared catch ladder. | all rows in §2 | `src/Infrastructure/Data/EfRepository.cs` (layering) |
| 6 | `GET /api/subscription-plans` | `ProductFamilies.ListProductsForProductFamily`, `Sites.ReadSite` | `src/PublicApi/CatalogTypeEndpoints/CatalogTypeListEndpoint.cs` |
| 7 | `POST /api/subscriptions`: validate handle against the plan list → resolve customer (lookup → claim → create) → list customer's subscriptions → existing live one for the plan is returned, else claim → `CreateSubscription` → record. | `ProductFamilies.ListProductsForProductFamily`, `Sites.ReadSite`, `Customers.ReadCustomerByReference`, `Customers.CreateCustomer`, `Customers.ListCustomerSubscriptions`, `Subscriptions.CreateSubscription`, `Subscriptions.FindSubscription` | `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` |
| 8 | `GET /api/my-subscriptions`: customer reference derived from the token → provider. Never needs a local row. | `Customers.ReadCustomerByReference`, `Customers.ListCustomerSubscriptions` | `src/PublicApi/CatalogTypeEndpoints/CatalogTypeListEndpoint.cs` |
| 9 | Extend `ExceptionMiddleware` for the billing exception (existing body shape `ErrorDetails`). | none | `src/PublicApi/Middleware/ExceptionMiddleware.cs` |
| 10 | Tests (service unit tests; gateway tests over a stub `HttpMessageHandler`; endpoint tests incl. 401) then one live run against the sandbox. | all | `tests/UnitTests`, `tests/PublicApiIntegrationTests` |

The `api-call` metered component needs no call: nothing in the request reports usage. A subscription is created without a `Components` entry.

## 2. CONTRACT SHEET

> ⚠ Signatures are generated code, verbatim: each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
>
> ⚠ Write every SDK type fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Common to every row: auth `options.BasicAuth`; server group `Production`; trailing parameters `RequestOptions? requestOptions = null, CancellationToken cancellationToken = default`; a no-throw sibling `{Operation}AsResult` exists.

### Operations

| Operation | Signature → returns | Request record members | Body model fields | Response fields read | Error case | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies` GET `/product_families/{product_family_id}/products.json` | `ListProductsForProductFamily(ListProductsForProductFamilyRequest request, …)` → `Task<IReadOnlyList<ProductResponse>>` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: `ProductFamilyId: string`, **required**, "either the product family's id or its handle prefixed with `handle:`" → send `"handle:" + Maxio:ProductFamilyHandle` · `Page: int` = 1 · `PerPage: int` = 20, max 200 (larger is changed to 200) · `IncludeArchived: bool?` → send `false`. Left out: `DateField`, `Filter`, `StartDate`, `EndDate`, `StartDatetime`, `EndDatetime`, `Include` | none | envelope `ProductResponse.Product` (required) → `Product` table below | **A** `ApiException<ListProductsForProductFamilyError>`: `TryGetString(out string?)` [404] · `TryGetRawError` [fallback]. ⚠ Only a 404 whose body is a JSON string gets this type; an empty or object 404 body surfaces as `ResponseDeserializationException` with `StatusCode` 404 | none in the SDK; drive `Page`/`PerPage` yourself; past the end = empty list | `map/operations/ProductFamilies.md`; `P/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `P/Errors/ListProductsForProductFamilyError.cs` |
| `client.Sites` GET site | `ReadSite(RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` → `Task<SiteResponse>` | takes no request record | none | envelope `SiteResponse.Site` (required) → `Currency (currency): string?` · `RelationshipInvoicingEnabled (relationship_invoicing_enabled): bool?` · `Test (test): bool?` | **B** `ApiException<RawError>` | none | `map/operations/Sites.md`; `P/Models/Site.cs` |
| `client.Customers` GET `/customers/lookup.json` | `ReadCustomerByReference(ReadCustomerByReferenceRequest request, …)` → `Task<CustomerResponse>` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`: `Reference: string`, **required** (query `reference`) | none | envelope `CustomerResponse.Customer` (required) → `Id (id): int?` · `Reference (reference): string?` · `Email (email): string?`. "Returns a customer by their unique reference ID. It will return a single match." | **B** `ApiException<RawError>`; not found is read off `StatusCode` (404). Any other status is a failure, never "not found" | none | `map/operations/Customers.md`; `P/Api/Customers.cs`; `P/Models/Customer.cs` |
| `client.Customers` POST `/customers.json` | `CreateCustomer(CreateCustomerOperationRequest request, …)` → `Task<CustomerResponse>` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest`: `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?` (always set it) | `CreateCustomerRequest.Customer (customer): CreateCustomer`, **required** → `FirstName (first_name): string`, **required** · `LastName (last_name): string`, **required** · `Email (email): string`, **required** · `Reference (reference): string?` → always send. Left out: address, tax, locale, phone, organization, `parent_id` and the rest | same envelope as above. Docs: "you can only create one customer for a given reference value"; "`reference` value must be unique" | **A** `ApiException<CreateCustomerError>`: `TryGetCustomerErrorResponseModel(out CustomerErrorResponseModel?)` [422] · `TryGetRawError` [fallback]. Payload: §2 *Error payloads* | none | `map/operations/Customers.md`; `P/Api/Customers.cs` remarks; `P/Models/CreateCustomer.cs` |
| `client.Customers` GET `/customers/{customer_id}/subscriptions.json` | `ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, …)` → `Task<IReadOnlyList<SubscriptionResponse>>` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest`: `CustomerId: int`, **required** | none | each item: `SubscriptionResponse.Subscription` (**nullable**) → `Subscription` table below | **B** `ApiException<RawError>` | not paged: no page inputs; docs: "Lists all subscriptions that belong to a customer" | `map/operations/Customers.md`; `P/Api/Customers.cs` |
| `client.Subscriptions` POST `/subscriptions.json` | `CreateSubscription(CreateSubscriptionOperationRequest request, …)` → `Task<SubscriptionResponse>` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest`: `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?` (always set it). No idempotency-key member on the record | `CreateSubscriptionRequest.Subscription (subscription): CreateSubscription`, **required** → fields in *CreateSubscription body* below (none marked required) | `SubscriptionResponse.Subscription` (**nullable**) | **A** `ApiException<CreateSubscriptionError>`: `TryGetErrorListResponseModel(out ErrorListResponseModel?)` [422] · `TryGetRawError` [fallback] | none | `map/operations/Subscriptions.md`; `P/Api/Subscriptions.cs` remarks; `P/Models/CreateSubscription.cs` |
| `client.Subscriptions` GET `/subscriptions/lookup.json` | `FindSubscription(FindSubscriptionRequest request, …)` → `Task<SubscriptionResponse>` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest`: `Reference: string?` (query `reference`; always send) | none | `SubscriptionResponse.Subscription` (**nullable**). "Finds a subscription by its reference." | **A** `ApiException<FindSubscriptionError>`: `TryGetNoContent(out RawError?)` [404 = not found] · `TryGetRawError` [fallback] | none | `map/operations/Subscriptions.md`; `P/Errors/FindSubscriptionError.cs` |

### CreateSubscription body (`P/Models/CreateSubscription.cs`)

| Field (wire): type | Doc rule tied to acceptance | Decision |
| --- | --- | --- |
| `ProductHandle (product_handle): string?` | "Required, unless a `product_id` is given instead" | send the validated plan handle |
| `CustomerId (customer_id): int?` | "Required, unless a `customer_reference` or a set of `customer_attributes` is given" | send the id resolved for the caller. Do not use `CustomerAttributes`: it creates another customer |
| `CustomerReference (customer_reference): string?` | alternative to `customer_id` | not sent |
| `Reference (reference): string?` | "The reference value (provided by your app) for the subscription itself." Uniqueness is **not** documented | always send, deterministic (§5 row 5) |
| `PaymentCollectionMethod (payment_collection_method): MaxioAdvancedBilling.Models.Enums.CollectionMethod?` | "legacy Statements Architecture: `invoice`, `automatic`. Relationship Invoicing Architecture: `remittance`, `automatic`, `prepaid`" | no payment profile is supplied → send `CollectionMethod.Invoice` when `Site.RelationshipInvoicingEnabled == false`, otherwise `CollectionMethod.Remittance`. Confirmed live: the sandbox accepted `remittance` and the subscription became `active` |

Doc-named fields left out: `PaymentProfileId` / `PaymentProfileAttributes` / `CreditCardAttributes` / `BankAccountAttributes` ("Payment information may be required … depending on the options for the Product": check `Product.RequireCreditCard` first, see invariants) · `ProductPricePointHandle` / `ProductPricePointId` (only for a non-default price point) · `NextBillingAt` (a future value suppresses the initial charge) · `InitialBillingAt` (creates in `awaiting_signup`) · `CalendarBilling` · `Ref` (an invalid value fails creation) · `AgreementAcceptance` ("Required when creating a subscription with Maxio Payments"; no payment details are taken here) · `Currency` (site default applies) · `ReceivesInvoiceEmails: string?` (documented default True: Maxio may e-mail the shopper's address). Serialized even if untouched, harmless: `defer_signup: false`, `dunning_communication_delay_enabled: false`.

### Response models

`MaxioAdvancedBilling.Models.Product` (`P/Models/Product.cs`), every member optional:

| Field (wire): type | Note |
| --- | --- |
| `Id (id): int?` | not stable; never persist or expose as the plan key |
| `Handle (handle): string?` | the plan key; skip an entry with no handle |
| `Name (name): string?`, `Description (description): string?` | |
| `PriceInCents (price_in_cents): long?` | integer cents |
| `Interval (interval): int?`, `IntervalUnit (interval_unit): MaxioAdvancedBilling.Models.Enums.IntervalUnit?` | renews every `Interval` × unit |
| `InitialChargeInCents: long?`, `TrialPriceInCents: long?`, `TrialInterval: int?`, `TrialIntervalUnit: IntervalUnit?` | optional to surface; other catalogs may use them |
| `RequireCreditCard (require_credit_card): bool?` | "whether a payment profile is required … for customers wishing to sign up". `RequestCreditCard` is deprecated, ignore it |
| `ArchivedAt (archived_at): DateTimeOffset?` | drop entries where it is set |
| `DefaultProductPricePointId (default_product_price_point_id): int?`, `ProductPricePointId`, `ProductPricePointHandle`, `ProductPricePointName` | not needed |
| `ProductFamily (product_family): ProductFamily?` → `Handle (handle): string?` | |

`Product` has no currency; the currency for plans is `Site.Currency`.

`MaxioAdvancedBilling.Models.Subscription` (`P/Models/Subscription.cs`), every member optional:

| Field (wire): type | Note |
| --- | --- |
| `Id (id): int?`, `Reference (reference): string?` | |
| `State (state): MaxioAdvancedBilling.Models.Enums.SubscriptionState?` | table below |
| `Product (product): Product?` | plan name, handle, interval; documented as null for subscriptions built without a product |
| `ProductPriceInCents (product_price_in_cents): long?` | "recurring amount of the product … currently subscribed"; may differ from the product's current price. Show this for a subscription, not `Product.PriceInCents` |
| `Currency (currency): string?` | |
| `CurrentPeriodStartedAt: DateTimeOffset?`, `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?` | "when the next regularly scheduled attempted charge will occur" |
| `NextAssessmentAt (next_assessment_at): DateTimeOffset?` | "when capture of payment will be tried or retried"; normally tracks `CurrentPeriodEndsAt`, diverges after a failed renewal |
| `CancelAtEndOfPeriod (cancel_at_end_of_period): bool?`, `CanceledAt (canceled_at)`, `DelayedCancelAt (delayed_cancel_at)`, `ScheduledCancellationAt (scheduled_cancellation_at)`, `ExpiresAt (expires_at)`, `CreatedAt (created_at)`, `ActivatedAt (activated_at)`: `DateTimeOffset?` | |
| `CancellationMethod: CancellationMethod?`, `CancellationMessage: string?`, `BalanceInCents: long?`, `PaymentCollectionMethod: CollectionMethod?` | optional |

Next billing date: `NextAssessmentAt ?? CurrentPeriodEndsAt`; null when the state is end-of-life or `CancelAtEndOfPeriod == true`.

### Error payloads

| Type | Members | Extracting messages | Source |
| --- | --- | --- | --- |
| `MaxioAdvancedBilling.Models.ErrorListResponseModel` | `Errors (errors): IReadOnlyList<string>`, required | the list itself | `P/Models/ErrorListResponseModel.cs` |
| `MaxioAdvancedBilling.Models.CustomerErrorResponseModel` | `Errors (errors): MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse?` | union: `TryGetCustomerError(out CustomerError?)` · `TryGetListOfString(out IReadOnlyList<string>?)` · `TryGetUnknown(out JsonElement)` | `P/Models/CustomerErrorResponseModel.cs`, `P/Models/AnyOf/ErrorsCustomerErrorResponse.cs` |
| `MaxioAdvancedBilling.Models.CustomerError` | `Customer (customer): string?` · `AdditionalProperties` (`IDictionary<string, JsonElement>`) | read both. An `errors` object keyed by any other field, e.g. `reference`, also lands in this arm with `Customer == null` and the text in `AdditionalProperties` | `P/Models/CustomerError.cs` |

The wording and shape of a duplicate-reference 422 are not documented (`UNVERIFIED`). Never recognise it by text: after **any** 422 from `CreateCustomer`, re-read `ReadCustomerByReference`; found → use it, 404 → report the validation failure.

### Enums (`OpenStringEnum<T>`, namespace `MaxioAdvancedBilling.Models.Enums`; `.Value` is the wire string, unknown values are preserved)

| Enum | Members (wire) | Source |
| --- | --- | --- |
| `SubscriptionState` | Live: `Active` (active), `Assessing` (assessing), `Pending` (pending), `Trialing` (trialing), `Paused` (paused). Problem: `PastDue` (past_due), `SoftFailure` (soft_failure), `Unpaid` (unpaid). End of life: `Canceled` (canceled), `Expired` (expired), `FailedToCreate` (failed_to_create), `OnHold` (on_hold), `Suspended` (suspended), `TrialEnded` (trial_ended). Not grouped in the docs: `AwaitingSignup` (awaiting_signup) | `P/Models/Enums/SubscriptionState.cs` |
| `CollectionMethod` | `Automatic` (automatic), `Remittance` (remittance), `Prepaid` (prepaid), `Invoice` (invoice) | `P/Models/Enums/CollectionMethod.cs` |
| `IntervalUnit` | `Day` (day), `Month` (month) | `P/Models/Enums/IntervalUnit.cs` |

"Blocks a second subscription to the same plan" = every state except `canceled`, `expired`, `failed_to_create`, `trial_ended`. `on_hold` and `suspended` can resume, so they still block, and so does an unknown state or a null one.

### Client construction, auth, server nodes

| Fact | Value | Source |
| --- | --- | --- |
| Registration | `services.AddMaxioAdvancedBillingClient(Action<MaxioAdvancedBillingClientOptions>? configure)` in namespace `MaxioAdvancedBilling` → `IHttpClientBuilder`; singleton `MaxioAdvancedBilling.MaxioAdvancedBillingClient`; `configure` gets the options only (no `IServiceProvider`) and runs when the client is first resolved | `P/ServiceCollectionExtensions.cs` |
| Auth | `options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }`; "The `username` is a Maxio Chargify API key. The `password` is `x`." Both members `required` | `sdk-map.md` *Servers & auth* |
| Environment | `options.Environment = MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (SDK default; the other member is `Eu`) | `P/Servers/ServerEnvironment.cs` |
| Subdomain | `options.Server.Production.Us.Site = <Maxio:Subdomain>`; SDK default is the literal `"subdomain"`, i.e. a wrong host if never set. Template `https://{site}.chargify.com` | `P/Servers/ProductionOptions.cs` |
| `Maxio:BaseUrl` override | when non-blank: `options.Server.Production.Us.BaseUrl = <Maxio:BaseUrl>`; leave it alone when blank. A literal URL is used as is: scheme, host, port and path prefix kept, trailing `/` trimmed, operation path appended | `P/Servers/ProductionOptions.cs`, `P/Core/Models/UrlTemplate.cs`, `P/Core/UriFactory.cs` |
| Server groups touched | `Production` only. `Ebb` (events ingestion) is not touched | `sdk-map.md` |
| Knobs | `options.Timeout: TimeSpan` = 100 s · `options.Retry: MaxioAdvancedBilling.Core.Configuration.RetryOptions` (`MaxRetries` 3, `Delay` 1 s, `BackoffFactor` 2, `MaxJitter` 500 ms) · `options.Logging: MaxioAdvancedBilling.Core.Configuration.LoggingOptions` · per call `new MaxioAdvancedBilling.Core.RequestOptions { MaxRetries, Timeout, Hooks, … }` | `sdk-map.md`; `P/Core/RequestOptions.cs` |
| Exceptions | `MaxioAdvancedBilling.Core.Exceptions`: `SdkException` ← `ApiException` (`StatusCode`, `Headers`) ← `ApiException<TError>` / `ResponseDeserializationException`; `SdkConnectionException` ← `SdkTimeoutException`; `AuthSchemeException`. `RawError`: `MaxioAdvancedBilling.Core.ErrorResponse`. `{Operation}Error`: `MaxioAdvancedBilling.Errors` | `sdk-map.md`; `P/Core/Exceptions/` |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The plan handle in `POST /api/subscriptions` must be the handle of a non-archived product returned for the configured family. A handle that exists on the site in another family is refused. | `CreateSubscription` ← `ListProductsForProductFamily` | the subscription service's subscribe method, before any claim or write, against the same plan-list method that serves `GET /api/subscription-plans`. If that list came back truncated and the handle is absent, fail as unavailable, do not answer "no such plan" |
| The chosen plan must be subscribable without a payment method: `Product.RequireCreditCard != true`, because this flow collects none. | `CreateSubscription` ← `ListProductsForProductFamily` | same check in the subscribe method; the plan DTO exposes the flag |

## 3. Trap notes

| # | Step | Hazard |
| --- | --- | --- |
| T1 | 1 | The SDK targets `net10.0;netstandard2.0` with C# 14; the net8.0 app consumes the `netstandard2.0` build, which needs the .NET 10 SDK to compile. It brings `System.Text.Json` 10.x and `Microsoft.Extensions.*` 10.x, while `ApplicationCore` references `System.Text.Json` 8.0.3 directly; referencing the SDK there invites a downgrade error. A scratch copy of the solution with the reference on Infrastructure builds with 0 errors. |
| T2 | 2 | How the SDK client is registered decides its lifetime, its `HttpClient` timeout and whether it ever notices a DNS change; the obvious choice leaves a process pinned to a dead address. **MUST load `maxio-advanced-billing:dotnet-client-initialization`** |
| T3 | 2 | A blank or missing key surfaces only as a failure on the first shopper's request unless something checks earlier. That check also runs in the two PublicApi test hosts, which have no `Maxio:` config: `tests/PublicApiIntegrationTests` (reads `appsettings.test.json`, which is loaded after user-secrets and so overrides them) and `tests/FunctionalTests/PublicApi/ApiTestFixture.cs` (environment `Testing`, no such file, no user-secrets). Both need non-secret placeholders that point away from the live site. **MUST load `maxio-advanced-billing:dotnet-authentication`** |
| T4 | 5, 7 | What `Timeout` actually bounds, and what a shopper really waits for when a handler makes up to six calls. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| T5 | 7 | Which statuses resend a `POST`, and the `Idempotency-Key` header visible on the wire that is not what it looks like. A wrong assumption bills twice. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| T6 | 7 | A create that ends without a readable answer (dropped connection, timeout, 5xx, an unreadable or empty 2xx, a cancelled token, including the shopper closing the tab) is not a failed create. Treating it as one releases the claim and invites a duplicate. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** and **`maxio-advanced-billing:dotnet-error-handling`** |
| T7 | 5 | Case A and Case B rows need different catches, a neighbouring operation's error type compiles and never matches, and `ExceptionMiddleware` currently writes `exception.Message` to the client, which for SDK exceptions contains the provider URL. **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| T8 | 5 | The lookup that gates `CreateCustomer`: turning the wrong failure into "not found" creates customers out of corrupt or refused responses. **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| T9 | 5 | One-record inputs, envelopes, and where the cancellation token goes in the argument list. **MUST load `maxio-advanced-billing:dotnet-calling-endpoints`** |
| T10 | 5, 6 | States and interval units are not C# enums, the customer error body is a union, validation attributes on the request records do not do what they suggest, and what a missing member turns into on read. **MUST load `maxio-advanced-billing:dotnet-models`** |
| T11 | 6 | A hand-driven page loop has no natural stop if the provider ignores `page`. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| T12 | 2, 5 | SDK logging: what is on by default under DI, and what an environment variable or body logging can print (e-mail and name are in the `CreateCustomer` body). **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| T13 | 10 | Which SDK exceptions a test can construct and which it cannot, when a request body can still be read, and how to test retries without real waits. **MUST load `maxio-advanced-billing:dotnet-testing`** |
| T14 | 4 | Not an SDK trap. A duplicate primary key raises a different exception per provider: `System.ArgumentException` from EF Core 8 InMemory (confirmed by a probe), `DbUpdateException` from SQL Server. After a failed insert the entity stays tracked, so later saves on the same `DbContext` fail again: use a separate scope/context for the claim or detach it. A stale concurrency-token update raises `DbUpdateConcurrencyException` on InMemory too (confirmed). |

## 4. REQUIRED READING (load all before implementation starts)

| Skill | Step it governs |
| --- | --- |
| `maxio-advanced-billing:dotnet-client-initialization` | 2: client registration |
| `maxio-advanced-billing:dotnet-authentication` | 2: credential and startup check |
| `maxio-advanced-billing:dotnet-calling-endpoints` | 5: every call |
| `maxio-advanced-billing:dotnet-models` | 5, 6: request bodies, enums, unions, mapping |
| `maxio-advanced-billing:dotnet-error-handling` | 5, 9: catch ladder and HTTP mapping |
| `maxio-advanced-billing:dotnet-configuration-resilience` | 2, 5, 6, 7: timeouts, retries, base URL, paging, unknown outcomes, logging |
| `maxio-advanced-billing:dotnet-testing` | 10: tests |

Hazard: a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | **Credential fail-fast** | Bound from `IConfiguration` section `Maxio:` into one settings type, validated at host start (`ValidateOnStart`). The host refuses to start when `Maxio:ApiKey` or `Maxio:ProductFamilyHandle` is missing or blank, when both `Maxio:BaseUrl` and `Maxio:Subdomain` are blank, or when a non-blank `Maxio:BaseUrl` is not an absolute http(s) URL. The Basic password is the documented constant `x`, not configuration. The message names the key and never the value. Test hosts get placeholders (T3). |
| 2 | **Secret sourcing & rotation** | User-secrets in development, the host's configuration provider elsewhere. Nothing in `appsettings*.json` except test placeholders. The options object is built once, when the singleton client is first resolved, so a rotated key takes effect after a restart; accepted, no live rotation is required. |
| 3 | **Total timeout budget** | `options.Timeout` = 10 s per attempt. The whole caller-visible operation gets one deadline: 20 s for the two GETs, 40 s for POST, enforced by one deadline in `SubscriptionService.WithinAsync`. A create already under way is not cut off by it: it is one attempt (10 s), so the worst case for POST is about 60 s. Settling an unknown write gets its own 10 s deadline on a token independent of the expired one and of the request's abort token. |
| 4 | **Retry decision, reads and writes** | Reads: client-wide `Retry.MaxRetries = 2`, `Delay` 500 ms. `CreateCustomer` and `CreateSubscription`: `new RequestOptions { MaxRetries = 0 }` on the call. |
| 5 | **Idempotency & ambiguous writes** | `CreateCustomer`: `CreateCustomer.Reference`, documented unique; reconciled with `ReadCustomerByReference`. `CreateSubscription`: no idempotency key exists on the record; it carries a deterministic `CreateSubscription.Reference` whose uniqueness is undocumented, so it is used only for reconciliation with `FindSubscription`, and the claim does the preventing. The injected `Idempotency-Key` header is not a key. Reference = customer reference + plan handle + *n*, where *n* is the first number whose reference none of the customer's listed subscriptions uses, ended ones included (`SubscriptionService.NextSubscriptionReference`). Racing requests compute the same value, re-subscribing after a cancellation gets a new one, and it survives loss of the local database. |
| 6 | **Observability** | Gateway logs at Warning: operation name, HTTP status, exception kind, provider messages of a 422. Information: customer/subscription created or reused, with ids. Warning (`IAppLogger` has no Error level): outcome still unknown after settling, with the claim key. No in-scope error body declares a correlation id, so none is available; failures are correlated through ASP.NET Core's request scope. PublicApi's default level is `Warning`, so the SDK's request lines are off and its retry and failure lines are on. |
| 7 | **Sensitive data** | `CreateCustomer` carries name and e-mail; no card or bank field is sent. `LogRequestBody` stays false. `LoggerFactory` is filled from the container by `AddMaxioAdvancedBillingClient`, which makes `MAXIO_ADVANCED_BILLING_LOG` inert; assign it explicitly on any client built by hand. No form bodies in scope, so the deny-list is unchanged. API key never logged. |
| 8 | **Environment selection** | Group `Production` only; `Ebb` untouched. Each deployment sets `Maxio:Subdomain` (→ `https://{site}.chargify.com`) or `Maxio:BaseUrl`. EU members exist, but the fixed key list has no environment key: an EU site is reached by setting `Maxio:BaseUrl`. The SDK declares no sandbox environment: test traffic is separated by site (subdomain + key), and automated tests use a stub handler or placeholder settings, never the live host. `Site.Test` tells a test site from a live one. |
| 9 | **Duplicate prevention under concurrency** | Both writes: see DUPLICATE CLAIMS. |
| 10 | **Partial results** | Plan list: `Truncated: bool` on the plan-list result and on the `GET /api/subscription-plans` response. `ListCustomerSubscriptions` is unpaged. |
| 11 | **Unknown outcomes** | Settled in the failing write's own `catch` by reference; if still not found, the claim stays in state `Unknown` and the next POST for the same key settles it. Caller gets 503 "being confirmed", never "failed". See UNKNOWN OUTCOMES. |
| 12 | **Missing local records** | `GET /api/my-subscriptions` starts from the token's user name, not from a row: reference → `ReadCustomerByReference` → `ListCustomerSubscriptions`. "None" is answered only on the provider's 404 or empty list. POST does the same reads before it claims, so a restart that empties the in-memory store creates no duplicate. |

### DUPLICATE CLAIMS

Claim row: a new `IAggregateRoot` entity in `CatalogContext` with a **string primary key**, `State` (Pending / Unknown / Completed), `ClaimedAt`, `HolderId` as the concurrency token, and nullable provider id. It cannot derive from `BaseEntity` (int id). SQL Server needs a migration. Order in both rows: claim → SDK call → record the result; release (delete) the row only when the provider definitively refused the call (4xx) and the re-read by reference does not find the resource. If that re-read itself fails the row is still released: the refusal is definitive, and the next attempt looks the resource up before writing.

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `Customers.CreateCustomer` | claim table in `CatalogContext`, key `customer:{customerReference}` | primary-key violation on inserting the claim | the claim store's `catch` around that insert (`DbUpdateException` for a key violation on SQL Server, `ArgumentException` on InMemory), translated to "already claimed"; the loser waits up to 15 s for the holder and shares its customer (`SubscriptionService.AwaitHolderAsync`), then throws `DuplicateException` (409, in progress) | `BillingClaimStore.TryClaimAsync` (called from `SubscriptionService.CreateOnceAsync`), then `MaxioBillingGateway.CreateCustomerAsync` |
| `Subscriptions.CreateSubscription` | claim table in `CatalogContext`, key `subscription:{subscriptionReference}` | primary-key violation on inserting the claim | the same claim-store `catch`; the loser loads the row: Pending → waits for the holder; Completed/Unknown/expired → `FindSubscription`, found → completes the row and returns it; nothing after 15 s → `DuplicateException` (409, in progress) | `BillingClaimStore.TryClaimAsync` (called from `SubscriptionService.CreateOnceAsync`), then `MaxioBillingGateway.CreateSubscriptionAsync` |

Stale claims: a Pending/Unknown row older than 2 minutes (longer than POST budget + settle budget) for which the provider lookup returns a definite 404 may be taken over, by `BillingClaimStore.TryTakeOverAsync`, which replaces the claim's `HolderId` (the concurrency token). The loser of that update gets `DbUpdateConcurrencyException` and goes back to waiting; a former holder can no longer change the claim. Any lookup result other than a definite 404 forbids takeover.

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ProductFamilies.ListProductsForProductFamily` (`PerPage` 200, stop on a page shorter than 200) | 10 pages (2,000 products) | `Truncated = true` on the plan-list result and on the endpoint's response body | `MaxioBillingGateway.ListPlansAsync` → `SubscriptionPlanListEndpoint.HandleAsync` |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `Customers.CreateCustomer` | `Customers.ReadCustomerByReference` | `CreateCustomer.Reference` sent on the write | the `catch` in `SubscriptionService.CreateOnceAsync` → `SettleFailedCreateAsync`; still unknown → claim `Unknown`, settled by `AwaitHolderAsync` on the next attempt | `Subscribe.ReturnsSubscriptionThatLandedDespiteLostConnection` (UnitTests); classification: `MaxioBillingGatewayTests.ReportsUnknownOutcomeWhenConnectionFailsDuringCreate` |
| `Subscriptions.CreateSubscription` | `Subscriptions.FindSubscription` | `CreateSubscription.Reference` sent on the write | the `catch` in `SubscriptionService.CreateOnceAsync` → `SettleFailedCreateAsync`; still unknown → claim `Unknown`, settled by `AwaitHolderAsync` / `SettleExistingAsync` on the next attempt | `SubscriptionEndpointsTest.ConfirmsSubscriptionWhenConnectionDropsAfterCreate`; `Subscribe.KeepsClaimWhenOutcomeStaysUnknownUntilItExpires`; `Subscribe.SettlesUnknownClaimWhenSubscriptionAppearsLater` |

## 6. Assumptions & Blockers

**Blockers:** none.

**Assumptions**

1. Collection method: `Remittance` (or `Invoice` on a legacy site). Confirmed live for `remittance`; `invoice` is covered only by a stubbed test.
2. `UNVERIFIED`: whether Maxio enforces uniqueness of a subscription `reference`. Nothing depends on it: the claim prevents duplicates, the reference only reconciles. After a 422 from `CreateSubscription`, still re-read `FindSubscription` before releasing the claim.
3. `UNVERIFIED`: whether a just-created subscription is visible to `FindSubscription` immediately. A 404 right after a lost connection therefore leaves the claim `Unknown`, it does not release it.
   Also seen live: `ListCustomerSubscriptions` can return a subscription as `pending`, without a billing date, while its create is still in flight; `SubscriptionService.SettleExistingAsync` waits for the holder in that case.
4. `MAXIO_ENVIRONMENT` in this run is the US environment, and there is no `Maxio:` key for it, so `ServerEnvironment.Us` is used; EU sites go through `Maxio:BaseUrl`.
5. One blocking subscription per shopper per plan; a shopper may hold different plans at once. Repeating a subscribe returns the existing subscription. Decided so: `SubscriptionService.SubscribeCoreAsync`.
6. Customer reference: deterministic from the token's user name, normalised to one case, with an application prefix. Identity user ids change on every in-memory restart and must not be used. If a user name is changed, the link to the Maxio customer is lost unless the customer is updated too. Maximum length of a reference is not documented. Decided: `eshopweb-` + the first 32 hex digits of the SHA-256 of the upper-cased user name, which keeps length and characters fixed: `SubscriptionService.CustomerReference`.
7. First and last name are required by the SDK, but `ApplicationUser` has neither: derive non-blank values (for example the e-mail's local part and a fixed last name). E-mail: `UserManager` lookup by user name, falling back to the user name. Decided: e-mail from `SubscriberResolver.ResolveAsync`; first name = the e-mail's local part, last name = `Shopper`: `SubscriptionService.EnsureCustomerAsync`.
8. A request with no plan handle is a 400. The Pro Plan is described as the default target, but its handle must not be hard-coded and no configuration key exists for it. Decided: 400, `SubscriptionService.SubscribeAsync`.
9. HTTP statuses: 201 created / 200 existing; 400 missing handle; 404 plan not offered; 422 plan needs a payment method, or provider validation refusal; 409 in progress; 502 provider credentials (401/403) or unusable response; 503 unreachable, throttled or outcome unknown. Decided so: `ExceptionMiddleware.ToStatusCode`, `CreateSubscriptionEndpoint.HandleAsync`.
10. `ReadSite` supplies plan currency and invoicing architecture; both change rarely, so the result can be cached in the existing `IMemoryCache`. If it fails, plans may be listed with a null currency, but a subscribe should fail rather than guess the collection method. Decided so, cached 10 minutes: `MaxioBillingGateway.GetSiteAsync`, `ListPlansAsync`, `CreateSubscriptionAsync`.
11. Maxio may e-mail invoices to the shopper's address (`ReceivesInvoiceEmails` defaults to True); seeded users have real-looking addresses. Decided: left at Maxio's default, because a remittance customer needs the invoice in order to pay: `MaxioBillingGateway.CreateSubscriptionAsync` does not send the field.

**To say at hand-over**

- The SDK reference is a `<ProjectReference>` into this machine's plugin directory: another machine, `.github/workflows/dotnetcore.yml` and `src/PublicApi/Dockerfile` cannot build until it is re-pointed.
- The workflow and Dockerfile also pin the .NET 8 SDK, which cannot compile the SDK's C# 14 source. `global.json` (`8.0.x`) does not block the .NET 10 SDK here: `dotnet --version` reports 10.0.400 in the repo.
- The claim-table migration cannot be exercised here (no SQL Server); only the in-memory path is testable in this environment.

## 7. Source labels

Rows cite the map page or source file they came from. `UNVERIFIED`: only live traffic can settle it. Application decisions name the member that implements them.
