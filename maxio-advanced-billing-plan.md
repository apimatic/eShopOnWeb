# Maxio Advanced Billing - integration plan (eShopOnWeb, `src/PublicApi`)

SDK root in every source cell: `sdk/dotnet/` inside the `maxio-advanced-billing` plugin (`map/...` and `src/MaxioAdvancedBilling/...` are relative to it; `src/MaxioAdvancedBilling/` is shortened to `SRC/`). No credential value belongs in this file or anywhere in the repo.

## 1. Scope & sequence

| # | Step | Operations / files |
| --- | --- | --- |
| 1 | Reference the SDK project from its own adapter project, `src/Infrastructure.Maxio/Infrastructure.Maxio.csproj` (referenced by PublicApi only, so `src/Web` keeps building without the plugin), through an overridable MSBuild property (see *Consumption*), and roll `global.json` forward | none |
| 2 | Settings type bound to `Maxio:` with startup validation; SDK client registration. Register from **PublicApi's `Program.cs` only**: `src/Infrastructure/Dependencies.cs` `ConfigureServices` is also called by `src/Web/Program.cs`, which has no Maxio configuration and must still start | client construction |
| 3 | ApplicationCore: billing models, `ISubscriptionService` + implementation, gateway interface, claim-store interface, caller-safe exceptions (exemplars: `src/ApplicationCore/Services/OrderService.cs`, `src/ApplicationCore/Exceptions/DuplicateException.cs`). ApplicationCore references neither the SDK nor EF Core | none |
| 4 | `src/Infrastructure.Maxio`: Maxio gateway (only class that names SDK types), one error-translation ladder, one call-budget wrapper | all operations below |
| 5 | Infrastructure: one claim entity, `BillingClaim` (string PK, `Kind` = customer or subscription) + configuration (exemplar `src/Infrastructure/Data/Config/OrderConfiguration.cs`), `DbSet` on `CatalogContext`, claim store, **and an EF migration + model snapshot update** in `src/Infrastructure/Data/Migrations` (the SQL Server path runs `Database.Migrate()` in `CatalogContextSeed.cs`; without a migration the tables do not exist there) | none |
| 6 | `GET /api/subscription-plans` | `ReadSite` (cached) -> `ListProductsForProductFamily` (paged) |
| 7 | `POST /api/subscriptions` | plan check via `ListProductsForProductFamily` -> `ReadCustomerByReference` -> claim -> `CreateCustomer` -> `ListCustomerSubscriptions` -> claim -> `FindSubscription` -> `CreateSubscription` -> record |
| 8 | `GET /api/my-subscriptions` | `ReadCustomerByReference` -> `ListCustomerSubscriptions` |
| 9 | Settlement of unknown outcomes: inside the failing write's `catch`, again on the next request for the same key, and in a hosted sweep | `FindSubscription`, `ReadCustomerByReference` |
| 10 | Endpoints per `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs`; exception mapping in `src/PublicApi/Middleware/ExceptionMiddleware.cs` (its `else` branch writes `exception.Message` to the wire, so every billing exception needs its own branch) | none |
| 11 | Tests: unit (`tests/UnitTests`, xunit + NSubstitute), HTTP-stub tests over the real SDK client, endpoint tests (`tests/PublicApiIntegrationTests`, MSTest) | stubbed |

All three routes require JWT bearer. Shopper = `User.Identity.Name` (`ClaimTypes.Name` is the only identity claim `src/Infrastructure/Identity/IdentityTokenClaimService.cs` issues besides roles). Never accept a shopper, customer id or reference from the request body.

## 2. CONTRACT SHEET

> **WARNING 1 - signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.**
>
> **WARNING 2 - write every SDK type fully-qualified with the namespace its source path implies, taken from the path given for THAT type, never from where a neighbouring type sits.**

Namespaces used: `MaxioAdvancedBilling` (client, options, `AddMaxioAdvancedBillingClient`) - `.Servers` (`ServerEnvironment`) - `.Core` (`RequestOptions`) - `.Core.Configuration` (`RetryOptions`, `LoggingOptions`) - `.Core.Authentication.Basic` (`BasicAuthCredentials`) - `.Core.Exceptions` (exceptions) - `.Core.ErrorResponse` (`RawError`) - `.Errors` (`{Operation}Error`) - `.Models` - `.Models.Enums` - `.Models.AnyOf` - `.Requests.ProductFamilies` / `.Requests.Customers` / `.Requests.Subscriptions`.

### Operations (all: server group `Production`, auth `BasicAuth`, trailing params `RequestOptions? requestOptions = null, CancellationToken cancellationToken = default`, no-throw sibling `{Operation}AsResult`)

| Operation (verb route) | Signature / return | Request record + members | Body fields sent | Response envelope + fields read | Error case | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies.ListProductsForProductFamily` (GET `/product_families/{product_family_id}/products.json`) | `ListProductsForProductFamily(ListProductsForProductFamilyRequest request, ...)` -> `IReadOnlyList<ProductResponse>` | `Requests.ProductFamilies.ListProductsForProductFamilyRequest`: `ProductFamilyId: string` **required** - "Either the product family's id or its handle prefixed with `handle:`"; `Page: int = 1`; `PerPage: int = 20` (max 200); `IncludeArchived: bool?` "Include archived products". Not used: `DateField`, `Filter`, `StartDate`, `EndDate`, `StartDatetime`, `EndDatetime`, `Include` | - | each item `ProductResponse.Product` (`product`, required) -> `Models.Product` table below | **A** `ApiException<ListProductsForProductFamilyError>`: `TryGetString(out string?)` [404], `TryGetRawError(out RawError?)` | page-based, no SDK helper; loop yourself (empty result set past the end) | `map/operations/ProductFamilies.md`, `SRC/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`, `SRC/Models/ProductResponse.cs` |
| `client.Sites.ReadSite` (site currency + invoicing architecture) | `ReadSite(RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` -> `SiteResponse` (**no request record**) | none | - | `SiteResponse.Site` (`site`, required) -> `Currency: string?` (`currency`), `RelationshipInvoicingEnabled: bool?` (`relationship_invoicing_enabled`), `DefaultPaymentCollectionMethod: string?` (`default_payment_collection_method`), `Test: bool?` (`test`) | **B** `ApiException<RawError>` | none | `map/operations/Sites.md`, `SRC/Models/Site.cs` |
| `client.Customers.ReadCustomerByReference` (GET `/customers/lookup.json?reference=`) | `ReadCustomerByReference(ReadCustomerByReferenceRequest request, ...)` -> `CustomerResponse` | `Requests.Customers.ReadCustomerByReferenceRequest`: `Reference: string` **required** | - | `CustomerResponse.Customer` (`customer`, required) -> `Id: int?` (`id`), `Reference: string?` (`reference`), `Email: string?` (`email`). "It will return a single match." | **B** `ApiException<RawError>`; the source declares **no** not-found status (see UNVERIFIED U2) | none | `map/operations/Customers.md`, `SRC/Models/Customer.cs` |
| `client.Customers.CreateCustomer` (POST `/customers.json`) | `CreateCustomer(CreateCustomerOperationRequest request, ...)` -> `CustomerResponse` | `Requests.Customers.CreateCustomerOperationRequest` (note the `Operation` infix): `Body: CreateCustomerRequest?` | `Models.CreateCustomerRequest.Customer` (`customer`): `CreateCustomer` **required** -> `FirstName` (`first_name`): string **required**; `LastName` (`last_name`): string **required**; `Email` (`email`): string **required**; `Reference` (`reference`): string? - **send it**: "the `reference` value must be unique ... you can only create one customer for a given reference value". Left out: address, tax/entity identifier, `locale`, `cc_emails`, `parent_id`, `branding_theme_id` and the rest (all optional) | as above | **A** `ApiException<CreateCustomerError>`: `TryGetCustomerErrorResponseModel(out CustomerErrorResponseModel?)` [422], `TryGetRawError`. Payload below | none | `map/operations/Customers.md`, `SRC/Api/Customers.cs` remarks, `SRC/Models/CreateCustomer.cs` |
| `client.Customers.ListCustomerSubscriptions` (GET `/customers/{customer_id}/subscriptions.json`) | `ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, ...)` -> `IReadOnlyList<SubscriptionResponse>` | `Requests.Customers.ListCustomerSubscriptionsRequest`: `CustomerId: int` **required** (only member - no filter, no page) | - | each `SubscriptionResponse.Subscription` (`subscription`, **nullable**) -> `Models.Subscription` table below. "Lists all subscriptions that belong to a customer"; `product` may be null on a site with the new Catalog experience | **B** `ApiException<RawError>` | none offered | `map/operations/Customers.md`, `SRC/Api/Customers.cs` remarks |
| `client.Subscriptions.CreateSubscription` (POST `/subscriptions.json`) | `CreateSubscription(CreateSubscriptionOperationRequest request, ...)` -> `SubscriptionResponse` | `Requests.Subscriptions.CreateSubscriptionOperationRequest` (`Operation` infix): `Body: CreateSubscriptionRequest?` | `Models.CreateSubscriptionRequest.Subscription` (`subscription`): `CreateSubscription` **required** -> nothing inside is marked required, but the prose requires: `ProductHandle` (`product_handle`): string? - required unless `product_id`; `CustomerId` (`customer_id`): int? - required unless `customer_reference` or `customer_attributes`; plus `Reference` (`reference`): string?; `PaymentCollectionMethod` (`payment_collection_method`): `CollectionMethod?`. Alternative not used: `CustomerReference` (`customer_reference`): string?. Left out, doc-named: `product_id`, `product_price_point_handle/id` (default price point), `customer_attributes` (would create a second customer), `payment_profile_id`, `payment_profile_attributes`, `credit_card_attributes`, `bank_account_attributes`, `next_billing_at` ("no payment will be captured at all"), `initial_billing_at`, `currency`, `components`, `net_terms`, `agreement_acceptance` ("Required when creating a subscription with Maxio Payments"). `DeferSignup` and `DunningCommunicationDelayEnabled` default to `false` and are therefore always on the wire | `SubscriptionResponse.Subscription` (**nullable**) | **A** `ApiException<CreateSubscriptionError>`: `TryGetErrorListResponseModel(out ErrorListResponseModel?)` [422] -> `Errors: IReadOnlyList<string>` (`errors`, required); `TryGetRawError` | none | `map/operations/Subscriptions.md`, `SRC/Models/CreateSubscription.cs`, `SRC/Api/Subscriptions.cs` remarks |
| `client.Subscriptions.FindSubscription` (GET `/subscriptions/lookup.json?reference=`) | `FindSubscription(FindSubscriptionRequest request, ...)` -> `SubscriptionResponse` | `Requests.Subscriptions.FindSubscriptionRequest`: `Reference: string?` (not marked required; never send it null) | - | `SubscriptionResponse.Subscription` (nullable). "Finds a subscription by its reference." | **A** `ApiException<FindSubscriptionError>`: `TryGetNoContent(out RawError?)` [404] = absent; `TryGetRawError` = any other status | none | `map/operations/Subscriptions.md`, `SRC/Requests/Subscriptions/FindSubscriptionRequest.cs` |
| `client.Subscriptions.ReadSubscription` (GET `/subscriptions/{subscription_id}.json`) | `ReadSubscription(ReadSubscriptionRequest request, ...)` -> `SubscriptionResponse` | `Requests.Subscriptions.ReadSubscriptionRequest`: `SubscriptionId: int` **required**; `Include: IReadOnlyList<SubscriptionInclude>?` | - | as above | **B** `ApiException<RawError>` | none | `map/operations/Subscriptions.md` |

Looked up and **not used**:
- `client.Subscriptions.ListSubscriptions` - `Requests.Subscriptions.ListSubscriptionsRequest`: `Page: int = 1`, `PerPage: int = 20` (max 200), `State: SubscriptionStateFilter?`, `CustomerId: int?`, `Product: ProductListSubscriptions?` ("Product handle is not supported"), `Q`, `QScope`. It cannot filter by plan handle, and `ListCustomerSubscriptions` already answers per customer. `SRC/Requests/Subscriptions/ListSubscriptionsRequest.cs`.
- `client.ProductFamilies.ReadProductFamily` - its record takes `Id: int` **required**, although its remarks say a `handle:my-family` form is accepted. The two generated definitions disagree, so a family **cannot** be read by handle through this SDK. Use `ListProductsForProductFamily` with `handle:`. If a family lookup is ever needed: `ListProductFamilies(new ListProductFamiliesRequest())` and match `ProductFamily.Handle`. `SRC/Requests/ProductFamilies/ReadProductFamilyRequest.cs`.
- `client.Products.ReadProductByHandle` - `ApiHandle: string` required; site-wide, so it is not evidence that this application offers the product.

### Response models - fields read

| Model | Fields (`Name (wire): type`) | Source |
| --- | --- | --- |
| `Models.Product` (every member nullable) | `Id (id): int?` - `Handle (handle): string?` - `Name (name): string?` - `Description (description): string?` - `PriceInCents (price_in_cents): long?` integer cents - `Interval (interval): int?` - `IntervalUnit (interval_unit): IntervalUnit?` - `TrialInterval (trial_interval): int?` - `TrialIntervalUnit (trial_interval_unit): IntervalUnit?` - `TrialPriceInCents (trial_price_in_cents): long?` - `InitialChargeInCents (initial_charge_in_cents): long?` - `RequireCreditCard (require_credit_card): bool?` "whether a payment profile is required ... to sign up on this product" (`RequestCreditCard` is deprecated; ignore) - `ArchivedAt (archived_at): DateTimeOffset?` - `ProductFamily (product_family): ProductFamily?` -> `Handle (handle): string?`. **There is no currency field on a product**: take it from `Site.Currency` | `SRC/Models/Product.cs` |
| `Models.Subscription` (every member nullable) | `Id (id): int?` - `State (state): SubscriptionState?` - `Reference (reference): string?` - `ProductPriceInCents (product_price_in_cents): long?` "the recurring amount of the product (and version), currently subscribed ... may differ from the current price of the product" -> the price to show for a subscription - `Currency (currency): string?` - `NextAssessmentAt (next_assessment_at): DateTimeOffset?` "when capture of payment will be tried or retried" - `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?` "when the next regularly scheduled attempted charge will occur" - `CurrentPeriodStartedAt`, `ActivatedAt`, `CreatedAt (created_at)`, `CanceledAt`, `ExpiresAt`: `DateTimeOffset?` - `CancelAtEndOfPeriod (cancel_at_end_of_period): bool?` - `BalanceInCents (balance_in_cents): long?` - `PaymentCollectionMethod (payment_collection_method): CollectionMethod?` - `Product (product): Product?` (name, handle, interval, interval unit) - `Customer (customer): Customer?` (`Id`, `Reference`) | `SRC/Models/Subscription.cs` |
| `Models.CustomerErrorResponseModel` [422 of `CreateCustomer`] | `Errors (errors): Models.AnyOf.ErrorsCustomerErrorResponse?` - union: `TryGetCustomerError(out CustomerError?)` -> `Customer (customer): string?`; `TryGetListOfString(out IReadOnlyList<string>?)`; `TryGetUnknown(out JsonElement)`; `Match(onCustomerError, onListOfString, otherwise)`. **No code identifies a duplicate reference**: it is free text in one of two shapes. Do not match on text. On any 422, re-read by reference: found -> use that customer; absent -> a genuine validation refusal | `SRC/Models/CustomerErrorResponseModel.cs`, `SRC/Models/AnyOf/ErrorsCustomerErrorResponse.cs`, `SRC/Models/CustomerError.cs` |

Next billing date decision: `NextAssessmentAt ?? CurrentPeriodEndsAt`; null when both are null or the state is terminal. Return cents (`long`) plus currency plus a decimal amount; interval as `interval` + `intervalUnit`.

### Enums (`SRC/Models/Enums/`; open string enums - unknown wire values can arrive)

| Enum | Members (wire) | Use |
| --- | --- | --- |
| `Models.Enums.SubscriptionState` | Source groups them. **Live**: `Active` (active), `Assessing` (assessing), `Pending` (pending), `Trialing` (trialing), `Paused` (paused). **Problem**: `PastDue` (past_due), `SoftFailure` (soft_failure), `Unpaid` (unpaid). **End of life**: `Canceled` (canceled), `Expired` (expired), `FailedToCreate` (failed_to_create), `OnHold` (on_hold), `Suspended` (suspended), `TrialEnded` (trial_ended). **Ungrouped**: `AwaitingSignup` (awaiting_signup) | Terminal for re-subscribe = `Canceled`, `Expired`, `FailedToCreate`, `TrialEnded` only. `OnHold` and `Suspended` are documented as able to return to active, so they still block. Every other value, **including unknown and null**, blocks a second subscription |
| `Models.Enums.CollectionMethod` | `Automatic` (automatic), `Remittance` (remittance), `Prepaid` (prepaid), `Invoice` (invoice). "For legacy Statements Architecture valid options are invoice, automatic. For current Relationship Invoicing Architecture valid options are remittance, automatic, prepaid." | see below |
| `Models.Enums.IntervalUnit` | `Day` (day), `Month` (month) | display |

**Collection method with no payment method on file.** Source facts: payment information "may be required ... depending on the options for the Product" (`require_credit_card`); without `next_billing_at`, "any trial and/or initial charges will be assessed and charged at the time of subscription creation. If the card cannot be successfully charged, the subscription will not be created"; the default when unset is the site's `default_payment_collection_method`, which differs per site. Decision: always send it explicitly - `CollectionMethod.Invoice` when `Site.RelationshipInvoicingEnabled == false`, otherwise `CollectionMethod.Remittance` - so nothing depends on a card or on a site default. Do not refuse locally on `RequireCreditCard`; let the provider's 422 decide and relay it.

### Client construction, auth, server node

| Fact | Value | Source |
| --- | --- | --- |
| Registration | `services.AddMaxioAdvancedBillingClient(Action<MaxioAdvancedBillingClientOptions>? configure = null)` -> `IHttpClientBuilder`; client is a singleton | `SRC/ServiceCollectionExtensions.cs` |
| Auth | `options.BasicAuth = new BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }`. Both members `required`. The literal `x` is the documented password convention, not a secret and not configurable | `sdk-map.md` *Servers & auth* |
| Environment | `options.Environment = ServerEnvironment.Us` (SDK default: `https://{site}.chargify.com`). `ServerEnvironment.Eu` = `https://{site}.ebilling.maxio.com`, "use only when you requested EU hosting". The task binds only four keys, none of which selects a region: **pin `Us`**; an EU account is reached by setting `Maxio:BaseUrl`. Do not invent a fifth key, and do not read `MAXIO_ENVIRONMENT` in code | `SRC/Servers/ServerEnvironment.cs`, `SRC/Servers/ProductionOptions.cs` |
| Site | `options.Server.Production.Us.Site = <Maxio:Subdomain>`. The SDK default is the literal `"subdomain"`, so an unset value silently calls a stranger's host. It is substituted into the host unescaped: validate it as a single DNS label | `SRC/Servers/ProductionOptions.cs` |
| Base URL override | When `Maxio:BaseUrl` is non-blank: `options.Server.Production.Us.BaseUrl = <value>` as given. A literal URL is used as is (a path prefix is kept; the SDK trims a trailing `/` before joining the route). Validate: absolute `http`/`https` URI, no query or fragment. When blank, do not assign it | `SRC/Servers/ProductionOptions.cs`, `SRC/Core/Models/UrlTemplate.cs` |
| Second server group | `Ebb` (`https://events.chargify.com/{site}`) serves event ingestion only; no operation in scope uses it. Leave it alone | `sdk-map.md` |
| Per-call options | `MaxioAdvancedBilling.Core.RequestOptions { Timeout: TimeSpan?, MaxRetries: int?, Headers, LogLevel, Hooks }` | `SRC/Core/RequestOptions.cs` |
| Options defaults | `Timeout` 100 s; `Retry` = 3 retries, 1 s delay, factor 2, jitter 500 ms, statuses 408/425/429/500/502/503/504, methods GET/HEAD/PUT/DELETE/OPTIONS | `sdk-map.md` |
| Exceptions | `SdkException` > `ApiException` (`StatusCode`) > `ApiException<TError>` and `ResponseDeserializationException`; `SdkConnectionException` > `SdkTimeoutException`; `AuthSchemeException`. After a write, `SdkConnectionException`, `SdkTimeoutException`, a status of 408 or >= 500, an unreadable 2xx, and expiry of our own budget token are all **ambiguous** | `sdk-map.md` *Error-handling model* |

### Consumption (checked by a scratch build of copies of ApplicationCore, Infrastructure and PublicApi outside the repo)

| Fact | Consequence |
| --- | --- |
| SDK targets `net10.0;netstandard2.0`, `LangVersion 14` | the net8.0 consumer binds the `netstandard2.0` build. Building needs the .NET 10 SDK, so `global.json` must roll forward (`latestMajor`), as the task says. The default C# version of a net8.0 project can call `AddMaxioAdvancedBillingClient` |
| The SDK folder has its own `Directory.Packages.props` and `Directory.Build.props` | the repo's central package management does not reach it and needs **no** new `PackageVersion` entries. Scratch build: 0 errors, no `NU1605`; `System.Text.Json` lifts to 10.x transitively in PublicApi's output. Existing `NU1507`/`NU1903` warnings are not caused by this |
| `AddOptions().Bind(...).ValidateOnStart()` | compiles in `Infrastructure.Maxio`, which references the `Microsoft.AspNetCore.App` framework |
| Assembly name `Maxio.AdvancedBilling.Sdk`, project `src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` | the reference points outside the repo. Put the path in one MSBuild property with a relative default (`MaxioSdkProject`, from `src/Infrastructure.Maxio`: `..\..\..\marketplace\plugins\maxio-advanced-billing\sdk\dotnet\src\MaxioAdvancedBilling\MaxioAdvancedBilling.csproj`), overridable with `-p:` or an environment variable. No absolute machine path in the published repo; never copy the SDK in. Tell the user that a CI runner, and the `src/PublicApi` Dockerfile (repo-only build context, .NET 8 SDK image), cannot build until the plugin and a .NET 10 SDK are available there |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The plan handle a caller posts must be a non-archived product handle that `GET /api/subscription-plans` would return for `Maxio:ProductFamilyHandle` | `CreateSubscription` <- `ListProductsForProductFamily` | the subscription service's subscribe method, before any claim or write: exact ordinal match against the offered list, then send the **matched product's** `Handle`. If the list was cut short and the handle is not in it, answer "cannot confirm the plan right now" (503), not "not offered" |
| The customer a subscription is created for, or read for, must be the one whose reference derives from the token's username | `CreateSubscription`, `ListCustomerSubscriptions` <- `ReadCustomerByReference` / `CreateCustomer` | the subscription service resolves the id from the shopper key on each request; no request field carries it. The gateway checks that the returned `Customer.Reference` equals the requested one |
| A subscription found by reference must be the one this claim is about | claim completion <- `FindSubscription` | the settlement method: compare `Subscription.Customer.Id` and `Subscription.Product.Handle` with the claim before recording it; a mismatch is an error, not a success |

### References and claim keys (application decisions, fixed here so both writes are searchable)

- Shopper key = username trimmed and lower-cased (invariant).
- Customer reference = `eshop-` + the first 32 hex characters of SHA-256(shopper key). Deterministic across restarts, bounded length, no email in URLs or logs.
- Subscription reference = `{customerReference}-{planHandle}-{n}`. `n` = the smallest positive integer whose reference is not already on one of this customer's subscriptions. The source does **not** say a subscription reference must be unique (only a customer's is documented so), so one reference per attempt keeps `FindSubscription` unambiguous either way.
- **At most one live subscription per (shopper, plan)**: before claiming, any non-terminal subscription on that plan in `ListCustomerSubscriptions` is returned as the result (200). No live one -> claim `n`.

### UNVERIFIED (only live traffic settles these; code defensively)

Live sandbox results: U1 works as sent. U2 is 404. U4 accepted, resulting state `active`. U3 and U5 were not provoked and stay `UNVERIFIED`; the directives are implemented.

| # | Fact | Directive |
| --- | --- | --- |
| U1 | The path parameter is percent-encoded, so `handle:<family>` goes out as `handle%3A<family>` (`SRC/Core/TemplateParamsFactory.cs`) | confirm on the first live `ListProductsForProductFamily`. If it 404s for a family known to exist, resolve the id with `ListProductFamilies` + handle match; never configure a numeric id |
| U2 | Status returned when no customer has the reference | treat exactly 404 as "absent". Every other status, and any unreadable body, is a failure - never "absent" |
| U3 | Whether Maxio rejects a duplicate subscription `reference` | never rely on it; the local claim is the guard. On a 422 from `CreateSubscription`, look the reference up before reporting a refusal and releasing the claim |
| U4 | That `Remittance` with no payment profile is accepted and what state results | prove with one live subscribe on the sandbox. Report whatever `state` comes back; never assume `active` |
| U5 | Whether `ListCustomerSubscriptions` includes canceled subscriptions and has no cap | call `FindSubscription` for the chosen reference right before creating: a terminal hit -> next `n` (bounded at 5 tries); a live hit -> return it |

## 3. Trap notes

| Step | Hazard | Load |
| --- | --- | --- |
| 1-2 | The registration extension fixes the lifetime of both the client and its connections; left alone, a long-running host can keep calling an address the provider has retired. | **MUST load `maxio-advanced-billing:dotnet-client-initialization`** |
| 2 | Which of `Environment`, `Server` and `BaseUrl` is read when, and what a value set on the wrong node does; it costs calls to a host nobody configured. | **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 2 | A blank or missing key surfaces far from its cause, and the SDK has a second credential source of its own that can mask it. | **MUST load `maxio-advanced-billing:dotnet-authentication`** |
| 4, 7 | What `Timeout` actually bounds, and what happens when it expires on a read; this handler makes up to eight calls in a row. | **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 7 | Which failures of a POST the SDK resends under default settings; getting it wrong bills twice. | **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 7 | Every POST carries a header that looks like deduplication; relying on it costs a second subscription. | **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 7, 9 | A write that threw is not a write that did not happen. | **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 6 | A page loop that trusts the provider to end it, or that ends itself quietly. | **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 4 | Naming a neighbouring operation's error type compiles and never matches; the operations here are a mix of Case A and Case B. | **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| 4, 10 | Which provider statuses may reach our caller unchanged and which would blame the shopper for our credentials or quota; and what an SDK exception message contains. | **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| 4 | Two operations have request records whose names do not follow the pattern, and the argument after the record is not the cancellation token. | **MUST load `maxio-advanced-billing:dotnet-calling-endpoints`** |
| 6-8 | `SubscriptionState`, `IntervalUnit` and `CollectionMethod` are not C# enums; a `switch`, a parse or a default JSON serialization of one does not do what it looks like. | **MUST load `maxio-advanced-billing:dotnet-models`** |
| 6 | `PerPage` carries a maximum attribute; what enforces it. | **MUST load `maxio-advanced-billing:dotnet-models`** |
| 7 | The 422 body of `CreateCustomer` is a union with an arm nobody declared. | **MUST load `maxio-advanced-billing:dotnet-models`** |
| 2, 4 | What the client logs by default under DI, and which switch puts names and emails in the log. | **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 11 | Reading a captured request body after the call, and stubbing a status when the case is a broken connection, each make a test that proves nothing. | **MUST load `maxio-advanced-billing:dotnet-testing`** |

Repo facts that bite (not SDK; checked with EF Core 8.0.2):
- The EF **in-memory** provider refuses a duplicate primary key with `System.ArgumentException` ("An item with the same key has already been added"), **not** `DbUpdateException`; SQL Server raises `DbUpdateException` (inner `SqlException` 2627/2601). A claim store catching only `DbUpdateException` turns a double click into a 500 here. Catch both around the claim's `SaveChanges` alone.
- 64 parallel inserts of one key in-memory: exactly 1 accepted. A stale update or delete with a concurrency token raises `DbUpdateConcurrencyException` on both providers.
- After a refused insert the entity stays tracked as `Added`, so the next `SaveChanges` on that `CatalogContext` fails again: detach it, or give the claim store its own context.
- ApplicationCore has no EF reference, so these catches live in Infrastructure.
- `tests/PublicApiIntegrationTests` starts the real host with `appsettings.test.json`. Once startup validation exists, that file needs obviously fake `Maxio:` values and a `Maxio:BaseUrl` on a non-routable `.invalid` host, so existing tests still boot and none can reach a live site.

## 4. REQUIRED READING (load all before implementation starts)

| Skill | Governs |
| --- | --- |
| `maxio-advanced-billing:dotnet-client-initialization` | steps 1-2: registration, lifetimes, transport |
| `maxio-advanced-billing:dotnet-authentication` | step 2: credential wiring and startup check |
| `maxio-advanced-billing:dotnet-configuration-resilience` | steps 2, 4, 6, 7, 9: server node, timeouts, retries, paging, logging, unknown outcomes |
| `maxio-advanced-billing:dotnet-calling-endpoints` | steps 4, 6-8: request records, call shape |
| `maxio-advanced-billing:dotnet-models` | steps 4, 6-8: enums, unions, nullability |
| `maxio-advanced-billing:dotnet-error-handling` | steps 4, 7, 10: the one translation ladder and its mapping |
| `maxio-advanced-billing:dotnet-testing` | step 11 |

Hazard row (always applies): a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | **Credential fail-fast** | Credentials come from `IConfiguration` section `Maxio:` into one settings type, validated at host start; PublicApi refuses to start when `Maxio:ApiKey` or `Maxio:ProductFamilyHandle` is missing or blank, when `Maxio:Subdomain` is missing or blank while `Maxio:BaseUrl` is blank, or when `Maxio:BaseUrl` is set but is not an absolute http(s) URI. Messages name the key, never the value. The password half is the constant `x`, so it cannot be blank. `BasicAuth` is always assigned from these settings, so the SDK's own variables never supply it |
| 2 | **Secret sourcing & rotation** | Development: .NET user-secrets of `src/PublicApi` (its `UserSecretsId` exists), loaded by the operator from `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, `MAXIO_DEFAULT_PRODUCT_FAMILY`. Elsewhere: `Maxio__ApiKey` etc. through the environment provider or the host's secret store. Nothing non-blank under `Maxio:` in any committed `appsettings*.json` except the fake test values. The options object is built once and held by the singleton client: **a rotated key needs a process restart**, which is acceptable here |
| 3 | **Total timeout budget** | The caller gets at most **15 s** on the two GETs and **40 s** on POST. Per attempt: 10 s (`options.Timeout`). One budget token per handler, created in a single wrapper in the service/gateway boundary: 15 s for reads; for POST 30 s, plus a separate 10 s token used only to settle an unknown write. GETs link to the request's cancellation. In POST, once the claim is taken, the write, settlement and recording do **not** link to the caller's disconnect, so closing the browser cannot strand a claim |
| 4 | **Retry decision, reads and writes** | Reads: 2 retries (`options.Retry`, 500 ms initial delay). `CreateCustomer` and `CreateSubscription`: `new RequestOptions { MaxRetries = 0 }` on the call |
| 5 | **Idempotency & ambiguous writes** | `CreateCustomer`: the provider-side key is body member `Reference`, documented unique; reconcile with `ReadCustomerByReference`. `CreateSubscription`: **no documented key**; `Reference` is searchable but not documented unique, so the local claim prevents duplicates and `FindSubscription` reconciles. The injected `Idempotency-Key` header is a fresh value per call and is not counted as a key for either |
| 6 | **Observability** | Information: subscription created / already present (customer reference, plan handle, Maxio subscription id, state). Warning: provider refusal (operation, status, provider error strings), claim refused, outcome unknown, list truncated. Error: provider 401/403, connection failure, unreadable body, settlement mismatch. The declared error bodies in scope carry **no** correlation id; log the operation name, HTTP status and the endpoint's own `CorrelationId()` (`src/PublicApi/BaseMessage.cs`). `src/PublicApi/appsettings.json` sets the default level to `Warning`, so add an `Information` level for the billing category or these lines will not appear |
| 7 | **Sensitive data** | Yes: `CreateCustomer` carries a name and an email; no card data is ever accepted or sent. `LogRequestBody` stays `false`, header logging stays off, `LoggerFactory` is the container's (set by the DI extension), no form bodies are in scope, and our own logs use the hashed reference, never the username or email |
| 8 | **Environment selection** | Two groups, two environments (see contract sheet). Scope touches `Production` only; `Environment` pinned to `Us`. Each deployment sets `Maxio:Subdomain`, or `Maxio:BaseUrl` (EU, proxy, mock). The SDK declares **no sandbox environment**: a sandbox is a separate site, so test traffic is separated by using the sandbox subdomain and its own API key; automated tests use a stub handler or a `.invalid` base URL. When the site is first read, log `Site.Test` at Information |
| 9 | **Duplicate prevention under concurrency** | Rows below. Store = the existing `CatalogContext`. In-memory it survives concurrent requests but not a restart; after a restart the pre-checks against Maxio (`ReadCustomerByReference`, `ListCustomerSubscriptions`, `FindSubscription`) recover the state, because every reference is deterministic |
| 10 | **Partial results** | Plan list returns an `isTruncated` boolean, true when the page cap stopped the loop. Row below |
| 11 | **Unknown outcomes** | Rows below. An unsettled write is stored as `Unknown` and answered **202** with a pending status - never 500 and never "failed" |
| 12 | **Missing local records** | `GET /api/my-subscriptions` never starts from a local row: it derives the reference from the token and asks Maxio. Absent customer (exactly 404) -> empty list; any other failure -> error, never an empty list. POST with a missing claim row runs the same provider lookups before writing |

**DUPLICATE CLAIMS** (order: claim -> SDK call -> record the result; release when the provider refuses)

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `BillingClaims` table in `CatalogContext`, kind `Customer`; **PK = customer reference**; columns: status (`Pending`/`Completed`/`Unknown`), Maxio id, claimed-at, concurrency token | the primary key refusing the second insert (in-memory and SQL Server alike) | the claim store's `catch` around the insert's `SaveChanges`: `ArgumentException` (in-memory) and `DbUpdateException` with a duplicate-key inner error (SQL Server) -> "already claimed". The service then polls the claim briefly (up to 10 s), then reads the customer by reference, else answers 202 | `BillingClaimStore.TryAddAsync` (from `SubscriptionService.AcquireAsync`), then `MaxioBillingGateway.CreateCustomerAsync` (from `SubscriptionService.EnsureCustomerAsync`) |
| `CreateSubscription` | the same `BillingClaims` table, kind `Subscription`; **PK = subscription reference** (shopper + plan + attempt `n`) | the primary key refusing the second insert: two simultaneous clicks compute the same `n` | the same claim-store `catch`. The service then waits briefly (up to 10 s) for the first request's result and returns that same subscription (200), else answers 202 | `BillingClaimStore.TryAddAsync` (from `SubscriptionService.AcquireAsync`), then `MaxioBillingGateway.CreateSubscriptionAsync` (from `SubscriptionService.CreateSubscriptionAsync`) |

Claim rules:
- Definite refusal (4xx other than 408, after the re-read finds nothing) -> delete the row.
- A row older than 2 minutes (more than the 40 s budget) that is `Pending` or `Unknown` may be taken over; an `Unknown` customer row at once, because Maxio refuses a duplicate customer reference. A younger `Unknown` subscription row is looked up but never re-sent (202). Takeover is only by an **update guarded by the concurrency token**; after takeover, look the reference up first and create only when it is absent.
- A `Completed` row whose subscription is now terminal, or absent and older than 2 minutes, -> next `n`; absent and younger -> 202.

**PAGED READS**

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` | `PerPage = 200`; stop at a page with fewer than 200 items; hard cap of 10 pages; the 15 s budget | `isTruncated` on the gateway's plan-list result and on the `GET /api/subscription-plans` response; POST reads the same field (see invariants) | `MaxioBillingGateway.ListPlansAsync` sets `PlanCatalog.IsTruncated`; `SubscriptionPlanListEndpoint.HandleAsync` returns it |

**UNKNOWN OUTCOMES**

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference` | the customer reference sent in the body | `catch` in `SubscriptionService.EnsureCustomerAsync` -> `SettleFailedWriteAsync`; later `SettleOutstandingAsync`, run by `BillingSettlementWorker` | `SubscriptionEndpointsTest.SettlesACreateWhoseAnswerWasLost(/customers.json)` |
| `CreateSubscription` | `FindSubscription` | the subscription reference sent in the body (the claim's PK) | `catch` in `SubscriptionService.CreateSubscriptionAsync` -> `SettleFailedWriteAsync`; later `SettleOutstandingAsync`, run by `BillingSettlementWorker` | `SubscriptionEndpointsTest.SettlesACreateWhoseAnswerWasLost(/subscriptions.json)` and `AnswersPendingAndNeverResendsWhileTheOutcomeIsUnknown` |

Settlement: found -> record `Completed` and return it as success. Absent or lookup failed -> mark `Unknown`, answer 202. `Unknown` rows are settled by the next POST for that key and by a hosted sweep in PublicApi (every minute): found -> `Completed`; still absent (exactly 404) 2 minutes after the claim -> delete the row so the shopper can try again. The test asserts: one POST reached the stub, the lookup followed, and the result is the found subscription (case 1) or 202 with an `Unknown` row (case 2).

### HTTP mapping at our boundary

| Outcome | Status |
| --- | --- |
| created / already subscribed (live) | 201 / 200, same body: plan, price, currency, interval, state, next billing date |
| outcome not yet known, or another request still in progress | 202 with a pending status |
| blank plan handle, or a plan not offered | 400 |
| no or invalid token | 401 (JWT middleware) |
| provider refused the request (422) | 422 with the provider's own `errors` strings |
| provider 401/403, configured family not found (404), unreadable body, connection failure, 5xx | 502, generic message |
| provider 429, our timeout, plan list truncated and plan not found in it | 503, generic message |

## 6. Assumptions & Blockers

**Blockers:** none.

**Assumptions**
1. Region: `Us`. No configuration key selects a region, so an EU-hosted site must set `Maxio:BaseUrl`. `MAXIO_ENVIRONMENT` is not one of the four bound keys and is ignored by the code.
2. `Maxio:Subdomain` is required only when `Maxio:BaseUrl` is blank; `Maxio:ApiKey` and `Maxio:ProductFamilyHandle` are always required.
3. Maxio requires a first name, last name and email; the application stores only a username, which is the email. First name = the part before `@`, last name = `Shopper`, email = the username. A username that is not an email address is refused with 400 rather than given an invented address.
4. Payment collection is sent as `remittance` (or `invoice` on a legacy-architecture site), so no card is needed. This should be accepted because both plans do not require a payment method, but the source cannot prove it (U4): confirm with one live subscribe. A different catalog whose plans require a payment method will get the provider's 422, relayed to the caller.
5. One live subscription per shopper and plan; different plans may coexist. Re-subscribing is allowed after `canceled`, `expired`, `failed_to_create` or `trial_ended`; `on_hold`, `suspended` and any unknown state still block.
6. `GET /api/my-subscriptions` returns all of the customer's subscriptions, terminal ones included, with their state - even one outside the configured family.
7. Plan prices are the product's default price in the site's primary currency (`Site.Currency`, cached for 10 minutes), because products carry no currency field.
8. The metered component `api-call` is out of scope: usage reporting and component prices are not requested.
9. The SDK is referenced from the plugin's location, outside the repo. The solution builds only where the plugin is present and a .NET 10 SDK is installed; `src/PublicApi/Dockerfile` and the CI workflow will not build as they stand. Say so in the hand-over.
10. With the in-memory store, a crash in the middle of a create is recovered from Maxio by reference after restart, not from a local row.
11. Decided in code: a waiting request polls every 250 ms for up to 10 s (`SubscriptionTimings`); the sweep settles up to 50 claims a minute (`SubscriptionService.SweepBatchSize`); the plan list is not cached, so GET and POST always read the current offer (`MaxioBillingGateway.ListPlansAsync`).
