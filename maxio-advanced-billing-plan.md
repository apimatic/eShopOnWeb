# Maxio Advanced Billing — integration plan and contract sheet

Source cells are relative to the plugin's SDK root, `sdk/dotnet/`. `src/…` below means `src/MaxioAdvancedBilling/…` there. Files of this repository are marked `repo:`.

## 1. Scope & sequence

| # | Step | Operations |
| --- | --- | --- |
| 1 | Build wiring: `global.json` roll-forward; `ProjectReference` from Infrastructure to the SDK project; restore. | — |
| 2 | Settings bound from `Maxio:` (`ApiKey`, `Subdomain`, `ProductFamilyHandle`, `BaseUrl`), validated on start; SDK client registered in **PublicApi only** (`Infrastructure.Dependencies.ConfigureServices` is also called by Web, which must not need Maxio keys). | — |
| 3 | Claim entity + EF configuration + migration in `CatalogContext` (string primary key). | — |
| 4 | Billing gateway (Infrastructure) behind an ApplicationCore port; one error ladder, one deadline. | all below |
| 5 | `GET /api/subscription-plans` | `ListProductsForProductFamily`, `ReadSite` (currency) |
| 6 | `POST /api/subscriptions`: validate plan handle against the offered list → ensure customer → look for an existing subscription → claim → create → record. | `ListProductsForProductFamily`, `ReadCustomerByReference`, `CreateCustomer`, `ListCustomerSubscriptions`, `ReadSite` (collection method), `CreateSubscription`, `FindSubscription` |
| 7 | `GET /api/my-subscriptions` | `ReadCustomerByReference`, `ListCustomerSubscriptions` |
| 8 | Settling of claims left unknown | `FindSubscription`, `ReadCustomerByReference` |
| 9 | Tests (stubbed transport), then an end-to-end run on the sandbox. | — |

Out of scope: components/usage, payment profiles, cancel/change plan, webhooks.

## 2. CONTRACT SHEET

> ⚠ Signatures are generated code, verbatim: each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own — never flat arguments.
>
> ⚠ Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Abbreviations: `M` = `MaxioAdvancedBilling.Models`, `E` = `MaxioAdvancedBilling.Models.Enums`, `Err` = `MaxioAdvancedBilling.Errors`, `Rq` = `MaxioAdvancedBilling.Requests`, `RO` = `MaxioAdvancedBilling.Core.RequestOptions`. Every signature ends with `RO? requestOptions = null, CancellationToken cancellationToken = default`, shown as `…`. Every operation also has an `{Operation}AsResult` sibling returning `MaxioAdvancedBilling.Core.Models.ApiResult<TResponse, TError>`. All seven operations use `BasicAuth` and server group `Production`.

### Operations

| Operation | Signature → return | Request record members | Body model fields sent | Response fields read | Error case | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies.ListProductsForProductFamily` — GET `/product_families/{product_family_id}/products.json` | `(Rq.ProductFamilies.ListProductsForProductFamilyRequest request, …)` → `Task<IReadOnlyList<M.ProductResponse>>` | `ProductFamilyId: string, required` — "either the product family's id or its handle prefixed with `handle:`", so pass `"handle:" + Maxio:ProductFamilyHandle`; `Page: int = 1`; `PerPage: int = 20` (max 200); `IncludeArchived: bool?`. Not used: `DateField`, `Filter`, `StartDate`, `EndDate`, `StartDatetime`, `EndDatetime`, `Include` | — | `ProductResponse.Product` (`product`, required) → table *Product* | **A** `Err.ListProductsForProductFamilyError`: `TryGetString(out string?)` [404]; `TryGetRawError(out RawError?)` [other] | No SDK helper. Loop `Page`/`PerPage` by hand; stop when a page holds fewer than `PerPage`; cap pages | `map/operations/ProductFamilies.md`; `src/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `src/Api/ProductFamilies.cs` |
| `client.Sites.ReadSite` — GET `/site.json` | `(RO? requestOptions = null, CancellationToken cancellationToken = default)` → `Task<M.SiteResponse>` | none (no request record) | — | `SiteResponse.Site` (`site`, required): `Currency` (`currency`): `string?`; `RelationshipInvoicingEnabled` (`relationship_invoicing_enabled`): `bool?`; `DefaultPaymentCollectionMethod` (`default_payment_collection_method`): `string?`; `Test` (`test`): `bool?`; `Subdomain` (`subdomain`): `string?` | **B** `RawError` | none | `map/operations/Sites.md`; `src/Models/Site.cs` |
| `client.Customers.ReadCustomerByReference` — GET `/customers/lookup.json?reference=` | `(Rq.Customers.ReadCustomerByReferenceRequest request, …)` → `Task<M.CustomerResponse>` | `Reference: string, required` | — | `CustomerResponse.Customer` (`customer`, required): `Id` (`id`): `int?`; `Reference` (`reference`): `string?`; `Email` (`email`): `string?` | **B** `RawError`; "not found" is read from `ApiException<RawError>.StatusCode` == 404 | none ("a single match") | `map/operations/Customers.md`; `src/Models/Customer.cs` |
| `client.Customers.CreateCustomer` — POST `/customers.json` | `(Rq.Customers.CreateCustomerOperationRequest request, …)` → `Task<M.CustomerResponse>` | `Body: M.CreateCustomerRequest?` — nullable but always set it | `CreateCustomerRequest.Customer` (`customer`): `M.CreateCustomer`, required → `FirstName` (`first_name`): `string`, required; `LastName` (`last_name`): `string`, required; `Email` (`email`): `string`, required; `Reference` (`reference`): `string?` — always set; "must be unique … one customer for a given reference value" | as above | **A** `Err.CreateCustomerError`: `TryGetCustomerErrorResponseModel(out M.CustomerErrorResponseModel?)` [422]; `TryGetRawError` [other] | none | `map/operations/Customers.md`; `src/Models/CreateCustomer.cs`; remarks in `src/Api/Customers.cs` |
| `client.Customers.ListCustomerSubscriptions` — GET `/customers/{customer_id}/subscriptions.json` | `(Rq.Customers.ListCustomerSubscriptionsRequest request, …)` → `Task<IReadOnlyList<M.SubscriptionResponse>>` | `CustomerId: int, required` | — | each `SubscriptionResponse.Subscription` (`subscription`): `M.Subscription?` — **nullable, not required** → table *Subscription* | **B** `RawError` | none: takes no page inputs; "Lists all subscriptions that belong to a customer" | `map/operations/Customers.md`; `src/Models/SubscriptionResponse.cs` |
| `client.Subscriptions.FindSubscription` — GET `/subscriptions/lookup.json?reference=` | `(Rq.Subscriptions.FindSubscriptionRequest request, …)` → `Task<M.SubscriptionResponse>` | `Reference: string?` — nullable, always set it | — | as above | **A** `Err.FindSubscriptionError`: `TryGetNoContent(out RawError?)` [404]; `TryGetRawError` [other] | none | `map/operations/Subscriptions.md`; `src/Errors/FindSubscriptionError.cs` |
| `client.Subscriptions.CreateSubscription` — POST `/subscriptions.json` | `(Rq.Subscriptions.CreateSubscriptionOperationRequest request, …)` → `Task<M.SubscriptionResponse>` | `Body: M.CreateSubscriptionRequest?` — nullable but always set it | `CreateSubscriptionRequest.Subscription` (`subscription`): `M.CreateSubscription`, required → table *CreateSubscription* | as above | **A** `Err.CreateSubscriptionError`: `TryGetErrorListResponseModel(out M.ErrorListResponseModel?)` [422]; `TryGetRawError` [other] | none | `map/operations/Subscriptions.md`; `src/Models/CreateSubscription.cs`; remarks in `src/Api/Subscriptions.cs` |

`ReadSubscription` is not needed: `ListCustomerSubscriptions` and `FindSubscription` return the same `M.Subscription`. If wanted: `client.Subscriptions.ReadSubscription(new Rq.Subscriptions.ReadSubscriptionRequest { SubscriptionId = int }, …)` → `M.SubscriptionResponse`, Case B.

`ReadProductFamily` cannot be called with a handle through this SDK: its `Id` is `required int`, although its remarks mention `handle:`. Use only `ListProductsForProductFamily`, whose id is a string. (`src/Requests/ProductFamilies/ReadProductFamilyRequest.cs`)

### *CreateSubscription* fields (`M.CreateSubscription`; the model marks nothing required) — `src/Models/CreateSubscription.cs`

| Field | Wire name: type | Send? |
| --- | --- | --- |
| `ProductHandle` | `product_handle`: `string?` | **Yes.** "Required, unless a `product_id` is given instead." |
| `CustomerId` | `customer_id`: `int?` | **Yes**, from `Customer.Id`. "Required, unless a `customer_reference` or `customer_attributes` is given." Send one identifier only. |
| `Reference` | `reference`: `string?` | **Yes.** "The reference value (provided by your app) for the subscription itself." This is what `FindSubscription` searches by. |
| `PaymentCollectionMethod` | `payment_collection_method`: `E.CollectionMethod?` | **Yes** — see the next table. |
| `CustomerReference` | `customer_reference`: `string?` | No, alternative to `CustomerId`. |
| `DeferSignup`, `DunningCommunicationDelayEnabled` | `defer_signup`, `dunning_communication_delay_enabled`: `bool? = false` | Not set, but their `false` defaults **are serialized** — expect them when asserting the body. |

Doc-named optional fields left out on purpose: `product_id`, `product_price_point_handle`/`_id` (the product's default price point applies), `custom_price`, `customer_attributes`, `payment_profile_id`, `payment_profile_attributes`, `credit_card_attributes`, `bank_account_attributes`, `agreement_acceptance` ("Required when creating a subscription with Maxio Payments"; no payment is captured), `next_billing_at`/`initial_billing_at` (omitted = activates now), `receives_invoice_emails` (documented default true), `net_terms`, `currency` (omitted = the site's), `components`, `coupon_codes`, `offer_id`.

### Collection method with no payment profile

| Fact | Source |
| --- | --- |
| Whether payment data is needed "depend[s] on the options for the Product"; the flag is `Product.RequireCreditCard`. | remarks of `CreateSubscription`; `src/Models/Product.cs` |
| Relationship Invoicing sites accept `remittance`, `automatic`, `prepaid`; legacy Statements sites accept `invoice`, `automatic`. | `src/Models/Enums/CollectionMethod.cs` |
| With no `next_billing_at`, "any trial and/or initial charges will be assessed and charged at the time of subscription creation. If the card cannot be successfully charged, the subscription will not be created." `automatic` with no profile therefore risks rejection on a paid plan. | `src/Models/CreateSubscription.cs` (`NextBillingAt`) |
| **Send** `E.CollectionMethod.Remittance`; send `E.CollectionMethod.Invoice` only when `Site.RelationshipInvoicingEnabled == false`. If `ReadSite` fails or the flag is null, send `Remittance` ("current" architecture). | derived from the rows above |
| That the site accepts it for the seeded plans | Confirmed live: 201, state `active`, for `eshop-pro` and `basic-plan`. |
| A plan with `RequireCreditCard == true` cannot be subscribed to here: refuse it before any write with a clear caller error. | `src/Models/Product.cs` |

### *Product* fields (`M.Product`, all nullable) — `src/Models/Product.cs`

`Id` (`id`): `int?` · `Handle` (`handle`): `string?` · `Name` (`name`): `string?` · `Description` (`description`): `string?` · `PriceInCents` (`price_in_cents`): `long?`, integer cents · `Interval` (`interval`): `int?` · `IntervalUnit` (`interval_unit`): `E.IntervalUnit?` · `ArchivedAt` (`archived_at`): `DateTimeOffset?` · `RequireCreditCard` (`require_credit_card`): `bool?` · `TrialInterval`/`TrialIntervalUnit`/`TrialPriceInCents` · `InitialChargeInCents` (`initial_charge_in_cents`): `long?` · `ProductFamily` (`product_family`): `M.ProductFamily?` with `Handle: string?`.

- **No currency on a product.** The plan currency is `Site.Currency`; if `ReadSite` fails, return the plan with a null currency rather than fail the list.
- **Archived products:** the SDK does not say what the server does when `include_archived` is omitted. Send `IncludeArchived = false` and also drop any product with `ArchivedAt != null`.
- Drop products with a null or blank `Handle`: they cannot be subscribed to by handle.

### *Subscription* fields (`M.Subscription`, all nullable) — `src/Models/Subscription.cs`

`Id` (`id`): `int?` · `Reference` (`reference`): `string?` · `State` (`state`): `E.SubscriptionState?` · `ProductPriceInCents` (`product_price_in_cents`): `long?` — the recurring amount of *this* subscription, may differ from today's product price · `Currency` (`currency`): `string?` · `NextAssessmentAt` (`next_assessment_at`): `DateTimeOffset?` — when payment capture is tried or retried · `CurrentPeriodEndsAt` (`current_period_ends_at`): `DateTimeOffset?` · `CancelAtEndOfPeriod` (`cancel_at_end_of_period`): `bool?` · `CanceledAt` (`canceled_at`), `ActivatedAt` (`activated_at`), `CreatedAt` (`created_at`): `DateTimeOffset?` · `PaymentCollectionMethod` (`payment_collection_method`): `E.CollectionMethod?` · `Product` (`product`): `M.Product?` — null for product-less subscriptions; supplies plan `Name`, `Handle`, `Interval`, `IntervalUnit` · `Customer` (`customer`): `M.Customer?`.

Next billing date = `NextAssessmentAt ?? CurrentPeriodEndsAt`. Price = `ProductPriceInCents ?? Product.PriceInCents`.

### Error payloads

| Type | Members | Source |
| --- | --- | --- |
| `M.CustomerErrorResponseModel` | `Errors` (`errors`): `MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse?` — union: `TryGetCustomerError(out M.CustomerError?)` (object body; `Customer` (`customer`): `string?`, other keys in `AdditionalProperties`), `TryGetListOfString(out IReadOnlyList<string>?)` (array body), `TryGetUnknown(out JsonElement)`; `Match(onCustomerError, onListOfString, otherwise)` | `src/Models/CustomerErrorResponseModel.cs`, `src/Models/AnyOf/ErrorsCustomerErrorResponse.cs` |
| `M.ErrorListResponseModel` | `Errors` (`errors`): `IReadOnlyList<string>`, **required** | `src/Models/ErrorListResponseModel.cs` |
| `ApiException` (abstract base) | `StatusCode`, `Headers`, `ContentType`, `Method`, `RequestUri`. Base of `ApiException<TError>` and `ResponseDeserializationException` | `src/Core/Exceptions/ApiException.cs` |

- **404 on `ListProductsForProductFamily`** is read as a JSON *string*; any other body shape (empty, object) surfaces as `ResponseDeserializationException` with `StatusCode` 404. Decide "family not found" from `ApiException.StatusCode`, not the accessor. It is a configuration fault, not an empty plan list. (`src/Errors/ListProductsForProductFamilyError.cs`)
- **Duplicate customer reference → 422.** The rule is documented; its message text and which union arm carries it are `UNVERIFIED`. Directive: never match on text; after *any* 422 (including an unreadable one) from `CreateCustomer`, call `ReadCustomerByReference` once — found means use it, 404 means a genuine validation failure.
- **Duplicate subscription reference:** the SDK documents no uniqueness rule for `reference`, so whether a second one is rejected is `UNVERIFIED`. Directive: do not rely on it for duplicate prevention; the claim does that. After a 422 from `CreateSubscription`, call `FindSubscription` by the reference sent — found means adopt it, 404 means a genuine validation failure.
- Whether a reference can be reused after its subscription ended is also `UNVERIFIED`. Directive: give each re-subscription its own deterministic reference (see §6, reference format).

### Enums needed

All are `OpenStringEnum<T>` in `MaxioAdvancedBilling.Models.Enums`: static members, `.Value` (wire string), `.IsKnownValue()`, `==`, `Match(…, otherwise)`. Not C# enums.

| Enum | Member = wire value | Source |
| --- | --- | --- |
| `IntervalUnit` | `Day` = `day`, `Month` = `month` | `src/Models/Enums/IntervalUnit.cs` |
| `CollectionMethod` | `Automatic` = `automatic`, `Remittance` = `remittance`, `Prepaid` = `prepaid`, `Invoice` = `invoice` | `src/Models/Enums/CollectionMethod.cs` |
| `SubscriptionState` | see next table | `src/Models/Enums/SubscriptionState.cs` |

| Docs class | States (member = wire) | Blocks a new subscribe to the same plan? |
| --- | --- | --- |
| Live | `Active` = `active`, `Trialing` = `trialing`, `Assessing` = `assessing` (transient), `Pending` = `pending` (transient, creation in progress), `Paused` = `paused` | Yes |
| Problem | `PastDue` = `past_due`, `SoftFailure` = `soft_failure`, `Unpaid` = `unpaid` | Yes — still enrolled |
| End of life, can come back | `OnHold` = `on_hold` ("expected … will resume"), `Suspended` = `suspended` (returns to active on prepayment) | Yes — a second one would double-bill on resume |
| End of life, ended | `Canceled` = `canceled`, `Expired` = `expired`, `FailedToCreate` = `failed_to_create`, `TrialEnded` = `trial_ended` | No |
| Not classed by the docs | `AwaitingSignup` = `awaiting_signup`; any unknown or null value | Yes — the safe side |

The class column is from the `State` doc in `src/Models/Subscription.cs`; the last column is this plan's reading of it. Return the wire value to the user as the state.

### Client construction, auth, servers

| Fact | Source |
| --- | --- |
| `new MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient httpClient, MaxioAdvancedBillingClientOptions options)`, or `services.AddMaxioAdvancedBillingClient(Action<MaxioAdvancedBillingClientOptions>? configure = null)` → `IHttpClientBuilder` (static class `MaxioAdvancedBilling.ServiceCollectionExtensions`). Registers a singleton; the callback gets no `IServiceProvider`, and runs once at first resolution. | `sdk-map.md`; `src/ServiceCollectionExtensions.cs` |
| Auth: `options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }`. The literal `x` is the documented password, not a secret. Setting it in code means the SDK's own fallback variables are never consulted. | `sdk-map.md` *Servers & auth* |
| `options.Environment`: `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (default) or `.Eu`. A real C# enum. | `src/Servers/ServerEnvironment.cs` |
| **Subdomain:** `options.Server.Production.Us.Site = <Maxio:Subdomain>` → `https://{site}.chargify.com`. SDK default for `Site` is the placeholder `"subdomain"`, so an unset value calls a wrong host silently. | `src/Servers/ProductionOptions.cs` |
| **BaseUrl:** when `Maxio:BaseUrl` is non-blank, `options.Server.Production.Us.BaseUrl = <Maxio:BaseUrl>`. Used as given: the SDK only replaces a literal `{site}` if present, trims trailing `/`, then appends the operation path, so a path prefix is kept. It must be set on the environment that `options.Environment` selects. | `src/Core/Models/UrlTemplate.cs`, `src/Core/UriFactory.cs` |
| **Second server group `Ebb`** (`https://events.chargify.com/{site}`, `options.Server.Ebb.Us.BaseUrl` / `.Site`): events ingestion only. No operation in scope uses it. Set `options.Server.Ebb.Us.Site` to the same subdomain for consistency; `Maxio:BaseUrl` does **not** go there. | `src/Servers/EbbOptions.cs` |
| The family handle is escaped in the path: `handle:x` goes out as `handle%3Ax`. A stub that matches raw paths must expect that. | `src/Core/TemplateParamsFactory.cs` |

### Build facts

| Fact | Source |
| --- | --- |
| SDK project: `src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`, assembly `Maxio.AdvancedBilling.Sdk`, targets `net10.0;netstandard2.0` — a `net8.0` project binds the `netstandard2.0` build. Not on NuGet; the reference path is local to this machine, so CI, Docker and other clones cannot build without the plugin. Do not copy the SDK source into the repository. | the csproj; `dotnet-getting-started` |
| It brings `System.Text.Json` 10.0.16 and `Microsoft.Extensions.*` 10.0.8; the repository pins `System.Text.Json` 8.0.3 (referenced by ApplicationCore). If restore reports a downgrade (`NU1605`), raise that pin in `repo:Directory.Packages.props` to at least 10.0.16. The SDK has its own `Directory.Packages.props`, so repository pins do not reach it. | SDK `Directory.Packages.props`; `repo:Directory.Packages.props` |
| Type-name clashes to expect: `Subscription`, `Customer`, `Product`, `Site`, `ServerOptions`. Do not name an application namespace segment `MaxioAdvancedBilling`: it would hide the SDK's root namespace. | `src/Models/` |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The plan handle a caller posts must be the `Handle` of a non-archived product returned for the configured family. A handle that exists elsewhere on the site is refused (404/400), before any customer or claim is written. If the handle is missing from a list that was cut short, answer "cannot verify" (503), not "no such plan". | `CreateSubscription` ← `ListProductsForProductFamily` | `SubscriptionService.GetOfferedPlanAsync`, called by `SubscribeAsync` before `CreateCustomer` and `CreateSubscription` |

The plan handle is the only such value. Customer id, customer reference and subscription reference are derived from the token's identity and are never accepted from the request.

## 3. Trap notes

| Step | Hazard |
| --- | --- |
| 2 | How long the singleton client's connections live, and what that does after a DNS change. **MUST load `maxio-advanced-billing:dotnet-client-initialization`** |
| 2 | Which `HttpClient` timeout sits beside the SDK's own on a client you build yourself (tests). **MUST load `maxio-advanced-billing:dotnet-client-initialization`** |
| 2 | A missing or blank credential part shows up on the first request, not at boot. **MUST load `maxio-advanced-billing:dotnet-authentication`** |
| 4 | What `options.Timeout` actually bounds, and what the default costs an interactive request. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 4 | Which statuses make the SDK send a `POST` twice. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 4 | What is logged by default once the client is registered in DI, and what turns body logging on without a code change. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 4 | Which exceptions escape a ladder of `ApiException<TError>`, and how your own cancellation surfaces. **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| 4 | Naming a neighbouring operation's error type in a `catch` compiles and never matches. **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| 4–7 | `repo:src/PublicApi/Middleware/ExceptionMiddleware.cs` writes `exception.Message` to the caller for every unmapped exception; provider exceptions carry URLs and type names. **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| 5–6 | Request records, `required` members and where `cancellationToken` goes. **MUST load `maxio-advanced-billing:dotnet-calling-endpoints`** |
| 5 | A hand-driven page loop with no bound of its own; a capped list that looks complete. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 5–7 | Reading open enums that carry a value this SDK does not know; reading the `errors` union; nullable everything on responses. **MUST load `maxio-advanced-billing:dotnet-models`** |
| 6 | A write whose connection drops, and the same write arriving twice, are two different problems. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 9 | Request bodies are gone by the time a test asserts on them; retry waits make tests slow. **MUST load `maxio-advanced-billing:dotnet-testing`** |

## 4. REQUIRED READING (load all before implementation starts)

| Skill | Governs |
| --- | --- |
| `maxio-advanced-billing:dotnet-client-initialization` | step 2 — registration, transport |
| `maxio-advanced-billing:dotnet-authentication` | step 2 — credentials, startup check |
| `maxio-advanced-billing:dotnet-calling-endpoints` | steps 5–7 — every call |
| `maxio-advanced-billing:dotnet-models` | steps 5–7 — payloads, enums, unions |
| `maxio-advanced-billing:dotnet-error-handling` | step 4 — the error ladder |
| `maxio-advanced-billing:dotnet-configuration-resilience` | steps 2, 4, 5, 6 — retries, budget, paging, logging, unknown writes |
| `maxio-advanced-billing:dotnet-testing` | step 9 |

⚠ Hazard: a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | **Credential fail-fast** | Bound from `IConfiguration` section `Maxio`, validated at host start in PublicApi. Refuse to start when `Maxio:ApiKey` or `Maxio:ProductFamilyHandle` is missing or blank, when `Maxio:Subdomain` is blank **and** `Maxio:BaseUrl` is blank, or when a non-blank `Maxio:BaseUrl` is not an absolute http(s) URI. The message names the key and never echoes a value. The password part is the constant `x`. Consequence: `repo:tests/PublicApiIntegrationTests` boots the real host, so its test host must supply obviously fake `Maxio:` values and a stubbed transport; its default Development environment would otherwise pick up user-secrets and reach the live sandbox. |
| 2 | **Secret sourcing & rotation** | .NET user-secrets on PublicApi in development; any `IConfiguration` provider when deployed. Never in a repository file. The options are built once at first resolution, so a rotated key needs a restart; accepted, none asked for. |
| 3 | **Total timeout budget** | Client `Timeout` = 5 s per attempt. All reads of one HTTP request share one 15 s deadline token owned by the gateway/service boundary and linked to the caller's abort. Each write gets its own 10 s bound, **not** linked to the caller's abort, so a closed browser cannot cut a write mid-flight. A settling re-read gets a fresh 5 s bound, because the first deadline may already be spent. Worst case for `POST /api/subscriptions`: 15 + 2 × (10 + 5) = 45 s; for the GETs: 15 s. |
| 4 | **Retry decision** | Reads: `RetryOptions { MaxRetries = 1, Delay = 500 ms }` on the client. `CreateCustomer` and `CreateSubscription`: `new RequestOptions { MaxRetries = 0, Timeout = 10 s }` on each call. |
| 5 | **Idempotency & ambiguous writes** | Neither write has a real idempotency key: no key member on either request record. The `Idempotency-Key` header the SDK sends is a new GUID per call and is not a key. `CreateCustomer`: unique `reference` (documented), reconciled by `ReadCustomerByReference`. `CreateSubscription`: deterministic `reference` (uniqueness undocumented), reconciled by `FindSubscription`. Both also sit behind a local claim. |
| 6 | **Observability** | Information: subscribe outcome with claim reference, plan handle, Maxio subscription id. Warning: unknown outcome, claim taken over, partial plan list. Error: provider failure with operation name, HTTP status and the provider's `errors` strings. No error model in scope carries a correlation id; a request-id response header is `UNVERIFIED` — log one from `ApiException.Headers` only if the first sandbox run shows it. Never log the user's name or email. |
| 7 | **Sensitive data** | Yes: `CreateCustomer` carries name and email. `LogRequestBody` stays off, `LoggerFactory` is assigned from the container so the SDK's log variable is inert, and no diagnostic of ours prints a request body. No form bodies in scope, so no deny-list additions. Paths log customer ids; query values (`reference`) are masked by the SDK. |
| 8 | **Environment selection** | Only group `Production` is used. Every deployment selects `ServerEnvironment.Us` and sets `Maxio:Subdomain`; `Maxio:BaseUrl` replaces the whole base address when set. There is no SDK sandbox environment: a sandbox is a separate site, so test traffic is kept off live systems by `Maxio:Subdomain` and that site's own API key. An EU-hosted site is reached by setting `Maxio:BaseUrl` to its EU address, since there is no allowed key for the environment. |
| 9 | **Duplicate prevention under concurrency** | See DUPLICATE CLAIMS. `CatalogContext` can hold a claim that outlives the process on SQL Server. On the in-memory provider the claim lives as long as the process, which is also the only process sharing that store; after a restart the look-up of existing Maxio subscriptions covers earlier ones. |
| 10 | **Partial results** | Plans list: `IsComplete` on the returned catalog and on the HTTP response. |
| 11 | **Unknown outcomes** | See UNKNOWN OUTCOMES. A lost connection, timeout, cancelled write bound, 5xx, or unreadable 2xx on a write are all treated as "may have happened", and so is a 408. Any other 4xx is a refusal. |
| 12 | **Missing local records** | `GET /api/my-subscriptions` never starts from the local claim: it looks the customer up at Maxio by the reference derived from the token, then lists. Maxio 404 for the customer → empty list. Any other failure → an error, never "none". On subscribe, a missing claim does not mean "not subscribed": the Maxio list is checked first. A completed claim whose subscription Maxio no longer returns (404) is stale and is released. |

### DUPLICATE CLAIMS

Order for every row: claim → SDK call → record the result.

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | New claim entity in `CatalogContext`; primary key = the customer reference string | The primary key, on the insert that precedes the SDK call | `catch` around the claim insert: `DbUpdateException` (SQL Server) and `ArgumentException` (EF in-memory duplicate key — confirm the type with a test). Then detach the refused entity, read the customer by reference, and use it if found; otherwise answer 409 "in progress" | `SubscriptionService.EnsureOnceAsync` (called by `EnsureCustomerAsync`) → `EfBillingClaimStore.TryAcquireAsync`, then `SubscriptionService.WriteUnderClaimAsync` → `MaxioBillingGateway.CreateCustomerAsync` |
| `CreateSubscription` | Same entity; primary key = the subscription reference string (customer reference + plan handle + ordinal) | The primary key, on the insert that precedes the SDK call | Same `catch`. Then `FindSubscription` by that reference and return it if found; otherwise answer 409 "in progress" through the repository's `DuplicateException` mapping | `SubscriptionService.EnsureOnceAsync` (called by `EnsureSubscriptionAsync`) → `EfBillingClaimStore.TryAcquireAsync`, then `SubscriptionService.WriteUnderClaimAsync` → `MaxioBillingGateway.CreateSubscriptionAsync` |

Claim lifecycle: `Pending` → `Completed` with the Maxio id, or deleted when Maxio refuses the call, or `Unknown`. Every change renews a 2-minute lease (`BillingClaim.Lease`). A caller refused the claim waits for its holder and then looks at Maxio again (`WaitForHolderAsync`); it answers 409 if the holder is not done in time or left the outcome unknown. A claim whose lease ran out is taken over only after a fresh look at Maxio found nothing, and the `Version` concurrency token lets one caller win (`EfBillingClaimStore.TryTakeOverAsync`).

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` | 10 pages × `PerPage = 200`, plus the 15 s read deadline | `IsComplete = false` on the plan catalog and on the `GET /api/subscription-plans` response | `MaxioBillingGateway.ListPlansAsync` sets `PlanCatalog.IsComplete`; `SubscriptionPlanListEndpoint.HandleAsync` copies it to the response |

`ListCustomerSubscriptions` takes no page inputs and is documented to return all, so it has no row.

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference` | the customer reference sent as `CreateCustomer.Reference` | `SubscriptionService.WriteUnderClaimAsync`, `catch` on `OutcomeUnknown` → `TryFindAsync`; otherwise `MarkUnknownAsync`, settled by `SettleClaimsAsync` (run by `BillingClaimSettler`) | `SubscriptionEndpointsTest.RecoversWhenTheConnectionDropsAfterMaxioCreatedTheRecords` |
| `CreateSubscription` | `FindSubscription` | the subscription reference sent as `CreateSubscription.Reference` | `SubscriptionService.WriteUnderClaimAsync`, `catch` on `OutcomeUnknown` → `TryFindAsync`; otherwise `MarkUnknownAsync`, settled by `SettleClaimsAsync` (run by `BillingClaimSettler`) | `SubscriptionEndpointsTest.RecoversWhenTheConnectionDropsAfterMaxioCreatedTheRecords`, `ReportsAnUnknownOutcomeAndDoesNotResendUntilItIsSafe`, `SettlesUnknownOutcomesInTheBackground` |

For both: re-read in the write's own `catch`, with a fresh time bound. Found → record `Completed` and carry on as a success. Not found, or the re-read fails → mark the claim `Unknown`, tell the caller the outcome is still being confirmed (not that it failed), and let the settling code re-read it: the user's next subscribe looks at Maxio first, and `BillingClaimSettler` sweeps every minute.

## 6. Assumptions & Blockers

**Blockers:** none.

**Assumptions**

1. **Decided** (`SubscriptionService.EnsureSubscriptionAsync`): one live subscription per user **per plan**; a second subscribe to the same plan returns the existing one, and subscribing to the other plan is allowed. The request only rules out duplicates from a double-click.
2. **Decided** (`BillingReferences`, `SubscriptionService.NextReference`): customer = `eshop-` + the first 32 hex digits of the SHA-256 of the normalised user name; subscription = that + plan handle + the first ordinal the customer has not used, so concurrent requests compute the same key and a later re-subscribe gets a new one. Maxio's length limit on `reference` is `UNVERIFIED`, so keep it short ASCII. A user who changes user name becomes a new customer.
3. **Decided** (`SubscriptionService.DescribeCustomerAsync`, `IdentityShopperDirectory`): `first_name` and `last_name` are required by the SDK model, but the application stores no names. They are derived from the user name, never blank. Email comes from the identity record, else the user name when it is an email address; never from the request.
4. **Decided** (`MySubscriptionListEndpoint`, `SubscriptionService.ListSubscriptionsAsync`): `GET /api/my-subscriptions` lists all of the user's subscriptions, newest first, ended ones included, each with its state and `isCurrent`.
5. **Decided** (`MaxioBillingGateway.ListPlansAsync`, `SubscriptionService.GetOfferedPlanAsync`): plans with `RequireCreditCard == true` are listed with `requiresPaymentMethod: true`; subscribing to one is refused with 422 before any write.
6. `MAXIO_ENVIRONMENT` has no matching `Maxio:` key, so the application ignores it and uses the US host unless `Maxio:BaseUrl` is set. If the variable names an EU site, set `Maxio:BaseUrl`.
7. `remittance` means Maxio issues an invoice the customer pays separately; nothing is charged at signup. This follows from "payment method not required". Invoice emails follow Maxio's default (on), so sandbox runs may email the demo users' addresses unless the site blocks it.
8. Seen live on the sandbox: `handle:` works on the products list, and `remittance` is accepted (subscriptions start `active`).
9. The SDK reference is a path into the plugin on this machine: CI (`repo:.github/workflows/dotnetcore.yml`) and the PublicApi Dockerfile cannot build until the SDK is available there. Say so at hand-over.
