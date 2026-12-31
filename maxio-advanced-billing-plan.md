# Maxio Advanced Billing — subscription billing plan (eShopOnWeb PublicApi)

All SDK paths are relative to the plugin's SDK root, `sdk/dotnet/`. `Models/…`, `Api/…`, `Requests/…`, `Errors/…`, `Servers/…`, `Core/…` abbreviate `src/MaxioAdvancedBilling/…`.

## 1. Scope & sequence

| # | Step | SDK operations |
| --- | --- | --- |
| 1 | Reference the SDK project from a new `src/Infrastructure.Maxio/Infrastructure.Maxio.csproj`, which only PublicApi references: Web references `Infrastructure` and must keep building without the plugin. `global.json` rolls forward to the .NET 10 SDK. | — |
| 2 | Settings type for section `Maxio` (`ApiKey`, `Subdomain`, `ProductFamilyHandle`, `BaseUrl`), validated on start; client registration in `AddMaxioBilling` (`Infrastructure.Maxio`), called **only from `src/PublicApi/Program.cs`** — `Infrastructure.Dependencies.ConfigureServices` is shared with Web, which has no Maxio settings and must still boot. | client construction |
| 3 | ApplicationCore: billing interface, plan/subscription result types, billing exceptions, claim entity. Infrastructure: claim EF config in `Data/Config`, `DbSet` on `CatalogContext`, SQL Server migration in `Data/Migrations`. | — |
| 4 | `GET /api/subscription-plans` — products of the configured family. | `ListProductsForProductFamily`, `ReadSite` |
| 5 | `POST /api/subscriptions` — (a) check the plan is offered; (b) ensure customer; (c) return the existing live subscription for that plan, else claim and create; (d) map plan/price/state/next billing date. | `ListProductsForProductFamily`, `ReadSite`, `ReadCustomerByReference`, `CreateCustomer`, `ListCustomerSubscriptions`, `CreateSubscription`, `FindSubscription` |
| 6 | `GET /api/my-subscriptions` — always read from Maxio, never from the claim table. | `ReadCustomerByReference`, `ListCustomerSubscriptions`, `FindSubscription` |
| 7 | Map billing exceptions in `src/PublicApi/Middleware/ExceptionMiddleware.cs`; today every unmapped exception becomes a 500 that echoes `exception.Message`. | — |
| 8 | Tests (stubbed transport), then an end-to-end run against the sandbox. | all |

## 2. CONTRACT SHEET

> **WARNING 1 — signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own; never flat arguments.**
>
> **WARNING 2 — write every SDK type fully-qualified with the namespace its source path implies, taken from the path given for THAT type, never from where a neighbouring type sits.**

Namespaces: root `MaxioAdvancedBilling` · `Models/` → `MaxioAdvancedBilling.Models` · `Models/Enums/` → `.Models.Enums` · `Models/AnyOf/` → `.Models.AnyOf` · `Errors/` → `.Errors` · `Requests/Customers/` → `.Requests.Customers` (same pattern for `.Requests.Subscriptions`, `.Requests.ProductFamilies`) · `Servers/` → `.Servers` · `Core/RequestOptions.cs` → `.Core` · `Core/Configuration/` → `.Core.Configuration` · `Core/Exceptions/` → `.Core.Exceptions` · `Core/ErrorResponse/` → `.Core.ErrorResponse` · `Core/Authentication/Basic/` → `.Core.Authentication.Basic`.

Every method below also takes `RequestOptions? requestOptions = null, CancellationToken cancellationToken = default` after the request record, and has an `{Operation}AsResult` sibling. All use server group `Production` and `options.BasicAuth`. None returns a `Pageable`.

### Operations

| Operation | Signature · route | Request record + body model | Response envelope + fields read | Error case | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies.ListProductsForProductFamily` | `Task<IReadOnlyList<ProductResponse>> ListProductsForProductFamily(ListProductsForProductFamilyRequest request, …)` · `GET /product_families/{product_family_id}/products.json` | `ProductFamilyId: string, required` — "Either the product family's id or its handle prefixed with `handle:`", so send `$"handle:{ProductFamilyHandle}"`. `Page: int` (default 1), `PerPage: int` (default 20, max 200), `IncludeArchived: bool?` ("Include archived products"; leave unset). Not used: `Filter`, `Include`, `DateField`, `Start*`/`End*`. | list of `ProductResponse` → `Product: Product, required`. Read `Handle (handle): string?`, `Name (name): string?`, `Description (description): string?`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): IntervalUnit?`, `RequireCreditCard (require_credit_card): bool?`, `ArchivedAt (archived_at): DateTimeOffset?`, `ProductFamily (product_family): ProductFamily?` → `Handle (handle): string?`. Product carries **no currency**. | **A** `ApiException<ListProductsForProductFamilyError>`: `TryGetString(out string?)` [404] · `TryGetRawError(out RawError?)` [other]. The 404 body is parsed as a JSON **string**; any other 404 body arrives as `ResponseDeserializationException` with `StatusCode` 404. | manual `page`/`per_page`; "If there are no results to return, then an empty result set will be returned" | `map/operations/ProductFamilies.md`, `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`, `Models/Product.cs`, `Models/ProductResponse.cs`, `Errors/ListProductsForProductFamilyError.cs` |
| `client.Sites.ReadSite` | `Task<SiteResponse> ReadSite(RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` — no request record | none | `SiteResponse` → `Site: Site, required`. Read `Currency (currency): string?`, `RelationshipInvoicingEnabled (relationship_invoicing_enabled): bool?`. Also present: `DefaultPaymentCollectionMethod (default_payment_collection_method): string?`, `Test (test): bool?`. | **B** `ApiException<RawError>` | none | `map/operations/Sites.md`, `Models/Site.cs`, `Models/SiteResponse.cs` |
| `client.Customers.ReadCustomerByReference` | `Task<CustomerResponse> ReadCustomerByReference(ReadCustomerByReferenceRequest request, …)` · `GET /customers/lookup.json?reference=` | `Reference: string, required` | `CustomerResponse` → `Customer: Customer, required`. Read `Id (id): int?`, `Reference (reference): string?`. Doc: "Returns a customer by their unique reference ID. It will return a single match." | **B** `ApiException<RawError>`; absence is `StatusCode` 404 and nothing else | none | `map/operations/Customers.md`, `Api/Customers.cs`, `Models/Customer.cs`, `Models/CustomerResponse.cs` |
| `client.Customers.CreateCustomer` | `Task<CustomerResponse> CreateCustomer(CreateCustomerOperationRequest request, …)` · `POST /customers.json` | `Body: CreateCustomerRequest?` → `Customer (customer): CreateCustomer, required` → `FirstName (first_name): string, required`, `LastName (last_name): string, required`, `Email (email): string, required`, `Reference (reference): string?`. **Uniqueness (documented): "you can only create one customer for a given reference value"; "If provided, the `reference` value must be unique."** Left out: address, locale, tax/VAT identifiers, `CcEmails`, `Organization`, `ParentId`. | as above | **A** `ApiException<CreateCustomerError>`: `TryGetCustomerErrorResponseModel(out CustomerErrorResponseModel?)` [422] · `TryGetRawError` [other]. Payload `Errors (errors): ErrorsCustomerErrorResponse?`, an AnyOf: `TryGetCustomerError(out CustomerError?)` (→ `Customer (customer): string?`) · `TryGetListOfString(out IReadOnlyList<string>?)` · `TryGetUnknown(out JsonElement)`. No error code: a duplicate reference is not distinguishable from other 422s by type, so re-read by reference. | none | `map/operations/Customers.md`, `Api/Customers.cs`, `Models/CreateCustomer.cs`, `Models/CreateCustomerRequest.cs`, `Errors/CreateCustomerError.cs`, `Models/AnyOf/ErrorsCustomerErrorResponse.cs` |
| `client.Customers.ListCustomerSubscriptions` | `Task<IReadOnlyList<SubscriptionResponse>> ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, …)` · `GET /customers/{customer_id}/subscriptions.json` | `CustomerId: int, required` (the id just read by reference; never stored or configured) | list of `SubscriptionResponse` → `Subscription (subscription): Subscription?` (**nullable**). Fields: *Subscription fields read* below. Doc: "Lists all subscriptions that belong to a customer." `Product` can be null. | **B** `ApiException<RawError>` | none: no `page`/`per_page` member, documented as returning all | `map/operations/Customers.md`, `Api/Customers.cs`, `Models/SubscriptionResponse.cs` |
| `client.Subscriptions.CreateSubscription` | `Task<SubscriptionResponse> CreateSubscription(CreateSubscriptionOperationRequest request, …)` · `POST /subscriptions.json` | `Body: CreateSubscriptionRequest?` → `Subscription (subscription): CreateSubscription, required`. Fields: *Subscribe body* below. | `SubscriptionResponse` → `Subscription: Subscription?` | **A** `ApiException<CreateSubscriptionError>`: `TryGetErrorListResponseModel(out ErrorListResponseModel?)` [422] → `Errors (errors): IReadOnlyList<string>, required` · `TryGetRawError` [other] | none | `map/operations/Subscriptions.md`, `Api/Subscriptions.cs`, `Models/CreateSubscription.cs`, `Errors/CreateSubscriptionError.cs`, `Models/ErrorListResponseModel.cs` |
| `client.Subscriptions.FindSubscription` | `Task<SubscriptionResponse> FindSubscription(FindSubscriptionRequest request, …)` · `GET /subscriptions/lookup.json?reference=` | `Reference: string?` — always set it. Doc: "Finds a subscription by its reference." | `SubscriptionResponse` → `Subscription: Subscription?` | **A** `ApiException<FindSubscriptionError>`: `TryGetNoContent(out RawError?)` [404 = absent] · `TryGetRawError` [other] | none | `map/operations/Subscriptions.md`, `Requests/Subscriptions/FindSubscriptionRequest.cs`, `Errors/FindSubscriptionError.cs` |

Not used, on purpose: `ListSubscriptions` (its `Product` filter takes id or name, "Product handle is not supported"; `ListCustomerSubscriptions` is exact and uncapped) · `ReadProductByHandle` (proves a product exists on the site, not that it is in the configured family) · `ReadProductFamily` (`Id` is typed `int`, so this SDK cannot pass `handle:`).

### Subscribe body (`Models/CreateSubscription.cs`)

| Property (wire): type | Send | What the source says |
| --- | --- | --- |
| `ProductHandle (product_handle): string?` | the validated plan handle | "Required, unless a `product_id` is given instead" |
| `CustomerId (customer_id): int?` | id from `ReadCustomerByReference`/`CreateCustomer` | "Required, unless a `customer_reference` or a set of `customer_attributes` is given". Send exactly one of the three. |
| `Reference (reference): string?` | the deterministic subscription reference (Decision D2) | "The reference value (provided by your app) for the subscription itself." **Uniqueness is not stated anywhere for subscriptions: `UNVERIFIED`.** It is a lookup key, not a duplicate guard. |
| `PaymentCollectionMethod (payment_collection_method): CollectionMethod?` | `CollectionMethod.Remittance` when `Site.RelationshipInvoicingEnabled == true`; `CollectionMethod.Invoice` when `false`; omit when the site read failed or the flag is null | "For legacy Statements Architecture valid options are `invoice`, `automatic`. For current Relationship Invoicing Architecture valid options are `remittance`, `automatic`, `prepaid`." |

Doc-named fields left out: `PaymentProfileId`, `PaymentProfileAttributes`, `CreditCardAttributes`, `BankAccountAttributes` ("Payment information may be required … depending on the options for the Product"; handled by the `RequireCreditCard` check) · `AgreementAcceptance` ("Required when creating a subscription with Maxio Payments"; no payment captured) · `ProductPricePointHandle` (default price point applies) · `NextBillingAt`/`InitialBillingAt` (omit to activate immediately) · `Components` (metered `api-call` is out of scope) · `NetTerms`, `ReceivesInvoiceEmails`, `CouponCodes`, `Currency`. `DeferSignup` and `DunningCommunicationDelayEnabled` default to `false` in the record and are always written to the wire; leave them.

### Subscription fields read (`Models/Subscription.cs`, all nullable)

| Need | Property (wire): type |
| --- | --- |
| id, for display/support only | `Id (id): int?` |
| plan | `Product (product): Product?` → `Handle`, `Name`, `Interval`, `IntervalUnit` |
| price actually subscribed | `ProductPriceInCents (product_price_in_cents): long?` ("may differ from the current price of the product"); fall back to `Product.PriceInCents` |
| currency | `Currency (currency): string?`; fall back to `Site.Currency` |
| state | `State (state): SubscriptionState?` → `.Value` is the wire string |
| next billing date | `NextAssessmentAt (next_assessment_at): DateTimeOffset?` ("when capture of payment will be tried or retried"); fall back to `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?`; null for end-of-life states |
| ownership / reconciliation | `Reference (reference): string?`, `Customer (customer): Customer?` → `Id`, `Reference` |
| extras | `CancelAtEndOfPeriod (cancel_at_end_of_period): bool?`, `CreatedAt (created_at): DateTimeOffset?` |

### Enums needed (static members, not C# enums; all open on read)

| Type | Members = wire values | Source |
| --- | --- | --- |
| `SubscriptionState` | Doc "Live": `Active`=`active`, `Assessing`=`assessing`, `Pending`=`pending`, `Trialing`=`trialing`, `Paused`=`paused`. Doc "Problem": `PastDue`=`past_due`, `SoftFailure`=`soft_failure`, `Unpaid`=`unpaid`. Doc "End of Life": `Canceled`=`canceled`, `Expired`=`expired`, `FailedToCreate`=`failed_to_create`, `TrialEnded`=`trial_ended`, `OnHold`=`on_hold` ("expected … will resume"), `Suspended`=`suspended` ("will return to an active state"). Not in the doc prose: `AwaitingSignup`=`awaiting_signup`. | `Models/Enums/SubscriptionState.cs` |
| `CollectionMethod` | `Automatic`=`automatic`, `Remittance`=`remittance`, `Prepaid`=`prepaid`, `Invoice`=`invoice` | `Models/Enums/CollectionMethod.cs` |
| `IntervalUnit` | `Day`=`day`, `Month`=`month` | `Models/Enums/IntervalUnit.cs` |

### Client construction, auth, server node

| Fact | Value | Source |
| --- | --- | --- |
| Registration | `services.AddMaxioAdvancedBillingClient(Action<MaxioAdvancedBillingClientOptions>? configure = null)` returns `IHttpClientBuilder`; registers a singleton. The callback gets no `IServiceProvider`: capture the bound settings or `IConfiguration`. Named client constant: `MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName`. | `src/MaxioAdvancedBilling/ServiceCollectionExtensions.cs` |
| Credential | `options.BasicAuth = new BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }`. The password is the literal `x`, documented, not a secret. | `src/MaxioAdvancedBilling/MaxioAdvancedBillingClientOptions.cs` |
| Environment | `options.Environment = ServerEnvironment.Us` (a real C# enum: `Us`, `Eu`). Do not write `ServerEnvironment.Default()`: it is a C# 14 static extension member and net8.0 projects compile as C# 12. | `Servers/ServerEnvironment.cs` |
| Subdomain | `options.Server.Production.Us.Site = <Maxio:Subdomain>` → `https://{site}.chargify.com`. The SDK default is the literal `"subdomain"`, so an unset value calls the wrong host instead of failing. | `Servers/ProductionOptions.cs` |
| Base URL override | When `Maxio:BaseUrl` is set: `options.Server.Production.Us.BaseUrl = <Maxio:BaseUrl>`. The value is used as given, http or https, any port. Resolution: replace a literal `{site}` if present, `TrimEnd('/')`, then append `/` + the operation path. So a trailing slash or none is equivalent, and a **path prefix is preserved** (`https://h/p/` → `https://h/p/subscriptions.json`). Set it on `Us`, the environment selected; a value on `Eu` is never read. | `Core/Models/UrlTemplate.cs`, `Core/UriFactory.cs` |
| Path/query encoding | Path and query values are `Uri.EscapeDataString`-encoded: `handle:x` goes out as `handle%3Ax`, `@` and `+` in a reference are safe. The live server decodes `handle%3A` in the path (sandbox run). Unused fallback if it answers 404 for a family known to exist: `client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest())`, match `ProductFamily.Handle`, pass `Id` as the string `ProductFamilyId`, resolved per process, never configured. | `Core/TemplateParamsFactory.cs`, `Core/QueryParameterFactory.cs`, `map/operations/ProductFamilies.md` |
| Per-call options | `new RequestOptions { MaxRetries = …, Timeout = … }` | `Core/RequestOptions.cs` |
| Real idempotency key | None on `CreateCustomerOperationRequest` or `CreateSubscriptionOperationRequest`; each has only `Body`. The `Idempotency-Key` header is a fresh `Guid.NewGuid()` per call. | `Requests/Customers/CreateCustomerOperationRequest.cs`, `Requests/Subscriptions/CreateSubscriptionOperationRequest.cs` |
| Target framework | Targets are `net10.0;netstandard2.0`; net8.0 projects consume the **netstandard2.0** asset. Consequences: building needs a compiler with C# `LangVersion 14` (the installed .NET 10 SDK); consumers may stay on C# 12 because the DI method is callable as an ordinary extension method; `System.Text.Json` 10.0.16 and `Microsoft.Extensions.*` 10.0.8 flow in transitively over the repo's 8.0.x pins. If restore reports NU1605, raise that package's `PackageVersion` in the repo's `Directory.Packages.props`; do not lower the SDK's. The SDK keeps its own `Directory.Packages.props` and `Directory.Build.props`, so the repo's central versions do not apply to it. | `src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`, `Directory.Packages.props`, `Directory.Build.props` |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The `planHandle` a caller posts must be the `Handle` of a product returned for the **configured family**, not archived, handle not blank, compared ordinally | `CreateSubscription` ← `ListProductsForProductFamily` | `SubscribeAsync` in the Maxio billing service, through the same private plan-listing member `GetPlansAsync` uses, before any claim, customer or subscription write. If that listing was cut short by the page cap and the handle was not seen, fail as provider-unavailable, never as "unknown plan". |
| The plan must be subscribable without card capture: `RequireCreditCard != true` | `CreateSubscription` ← `ListProductsForProductFamily` | same check in `SubscribeAsync`; refuse with 422 before any write. The plan list exposes the flag. |
| The customer a subscription is created for is the one whose `Reference` derives from the token's username | `CreateSubscription` ← `ReadCustomerByReference` / `CreateCustomer` | `EnsureCustomerAsync`, called by `SubscribeAsync`; takes no customer value from the request body |
| A subscription re-read by reference belongs to the caller's customer (`Customer.Id` or `Customer.Reference` matches) | `FindSubscription` ← `ReadCustomerByReference` / `CreateCustomer` | `FindOwnSubscriptionAsync`, before its result is returned; a mismatch is an error, not a match |
| A listed subscription is shown only to its owner | `ListCustomerSubscriptions` ← `ReadCustomerByReference` | `GetSubscriptionsAsync`; the customer id comes only from the lookup by the token's reference |

### Application decisions the SDK facts force

| # | SDK fact | Decision to implement | Source |
| --- | --- | --- | --- |
| D1 | Customer `reference` is unique at Maxio. `AuthenticateEndpoint` puts the username into the token **exactly as the user typed it**, so casing varies per login for one user. | Customer reference = trimmed, lower-invariant username. Normalize before every lookup, claim and create. | Decided as written: `MaxioSubscriptionBillingService.CustomerReference` |
| D2 | A subscription keeps its reference after cancellation; reuse is not documented as allowed or refused. | Subscription reference = `{customerReference}:{planHandle}:{n}`, where `n` = 1 + the highest suffix among references with that prefix in `ListCustomerSubscriptions` (every state), or 1 if none. Deterministic, survives restarts, and two racing callers compute the same value. | Decided as written: `MaxioSubscriptionBillingService.SubscribeAsync` and `NextNumber` |
| D3 | States are grouped live / problem / end-of-life, and the enum is open. | "Already subscribed" = same `Product.Handle` in any state **except** `canceled`, `expired`, `failed_to_create`, `trial_ended`. `on_hold`, `suspended`, `awaiting_signup` and unknown states block a second subscription. | Decided as written: `MaxioGateway.ToSubscription` (`IsLive`), read by `SubscribeAsync` |
| D4 | `CreateCustomer` requires non-null first name, last name and email; the token has only the username and `ApplicationUser` has no name fields. | Email = the Identity user's email, else the username if it is an address, else refuse with 422. First name = the email's local part; last name = a fixed non-blank label. Whether Maxio accepts blank names is `UNVERIFIED`, so never send blank. | Decided as written: `MaxioSubscriptionBillingService.EnsureCustomerAsync`, email from `IUserEmailLookup` / `UserEmailLookup`; last name `Customer` |
| D5 | Products carry no currency; `Site.Currency` does. The site read also picks the collection method. | Cache the site read in `IMemoryCache` (already registered) for 10 minutes. It is best effort: on failure log, return a null currency, omit the collection method. Never cache a failure. | Decided as written: `MaxioSubscriptionBillingService.TryGetSiteAsync`, `MaxioGateway.ReadSiteAsync` |
| D6 | Prices are integer cents. | Return `priceInCents` and a decimal `price` (cents / 100m) with `currency`, `interval`, `intervalUnit`. | Decided as written: `MappingProfile` (`SubscriptionPlanDto`, `SubscriptionDto`) |
| D7 | — | `201` for a new subscription, `200` for an existing live one, `202` with `status: "processing"` while an outcome is unsettled; `400` blank `planHandle`, `404` plan not offered, `401` no username in the token. | Decided as written: `CreateSubscriptionEndpoint.HandleAsync`, `ExceptionMiddleware.MapToStatusCode` |

## 3. Trap notes

| Step | Hazard |
| --- | --- |
| 2 | The client is a singleton over one `HttpClient`; what that does to DNS changes and to the transport you must configure is not visible in the signature. **MUST load `dotnet-client-initialization`** |
| 2 | A blank or missing API key does not fail construction, only a later request, and the SDK has its own fallback source for an unset credential. **MUST load `dotnet-authentication`** |
| 2 | Which server options are read, and when, relative to construction: a value set in the wrong place or too late is silently ignored and traffic goes to the default host. **MUST load `dotnet-configuration-resilience`** |
| 4, 5, 6 | What `Timeout` actually bounds versus what the caller waits, and how `HttpClient.Timeout` interacts with it; wrong assumptions multiply the endpoint's worst case. **MUST load `dotnet-configuration-resilience`** |
| 4 | This list does not page itself, and its loop has no guaranteed end; getting the stop condition wrong drops plans or never returns. **MUST load `dotnet-configuration-resilience`** |
| 5 | Some statuses are resent even on POST under the default retry settings; the cost is a second customer or subscription. **MUST load `dotnet-configuration-resilience`** |
| 5 | A connection lost during a write is not evidence that nothing happened; treating it as failure produces the duplicate on the user's retry. **MUST load `dotnet-configuration-resilience`** |
| 5 | The two write bodies are nested envelopes with `required` members, and an operation's request record is a different type from its body model with a near-identical name. **MUST load `dotnet-calling-endpoints`** |
| 4, 5, 6 | Enum-typed fields are not C# enums; `switch`, casts and `Enum.Parse` do not behave, and undeclared values arrive at runtime. **MUST load `dotnet-models`** |
| 5 | The customer 422 payload is a union that may match no declared variant. **MUST load `dotnet-models`** |
| 4, 5, 6 | Case A and Case B operations are mixed on one code path; catching the wrong closed generic compiles and never matches. **MUST load `dotnet-error-handling`** |
| 5, 6 | A lookup gates a create: turning any failure other than a genuine miss into "absent" creates a duplicate. **MUST load `dotnet-error-handling`** |
| 7 | Provider 401/403/429 are not the shopper's fault, and SDK messages carry URLs and type names. **MUST load `dotnet-error-handling`** |
| 5 | Turning on body logging, or leaving the logger factory unset on a hand-built client, can write customer email and names to logs. **MUST load `dotnet-configuration-resilience`** |
| 8 | Request bodies are not readable after the call, retries add waiting time, and an unset credential fails before the stub is reached. **MUST load `dotnet-testing`** |

## 4. REQUIRED READING — load all before implementation starts

| Skill | Governs |
| --- | --- |
| `maxio-advanced-billing:dotnet-client-initialization` | step 2: registration, transport |
| `maxio-advanced-billing:dotnet-authentication` | step 2: credential, startup check |
| `maxio-advanced-billing:dotnet-configuration-resilience` | steps 2, 4, 5, 6: server node, retries, budgets, paging, unknown outcomes, logging |
| `maxio-advanced-billing:dotnet-calling-endpoints` | steps 4, 5, 6: every call |
| `maxio-advanced-billing:dotnet-models` | steps 4, 5, 6: bodies, enums, union |
| `maxio-advanced-billing:dotnet-error-handling` | steps 4–7: catch ladder, middleware mapping |
| `maxio-advanced-billing:dotnet-testing` | step 8 |

Hazard for `dotnet-error-handling`: a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | **Credential fail-fast** | Bound from `IConfiguration` section `Maxio`, set in code, so the SDK's own variables are never consulted. `ValidateOnStart` refuses to boot when `Maxio:ApiKey` or `Maxio:ProductFamilyHandle` is missing/blank, when `Maxio:Subdomain` is missing/blank **and** `Maxio:BaseUrl` is blank, or when `Maxio:BaseUrl` is set but is not an absolute http/https URI. Messages name the key, never the value. The password is the constant `x`, so there is no second part to check. The existing test hosts (`PublicApiIntegrationTests` `ProgramTest`, `FunctionalTests` `TestApiApplication`) boot this Program and must be given dummy `Maxio` settings with an unroutable `Maxio:BaseUrl`. |
| 2 | **Secret sourcing & rotation** | Development: .NET user-secrets on PublicApi (its `UserSecretsId` exists; loaded only in the Development environment). Elsewhere: the `Maxio__ApiKey` environment form or the host's secret store through `IConfiguration`. The options object is built once when the client is first resolved, so a rotated key takes effect on restart. Restart is accepted; no rotation requirement was given. |
| 3 | **Total timeout budget** | Reads: `Timeout` 5 s per attempt. GET endpoints: 12 s total. POST: 25 s for everything up to the last write (that includes waiting for a concurrent request), then `CreateSubscription` 12 s + settle 4 s; **41 s worst case**. `CreateCustomer` has 8 s + settle 4 s inside the 25 s. Enforced by `MaxioSubscriptionBillingService.WithinAsync`, with a linked `CancellationTokenSource`. Pre-write calls link to the request's abort token; writes and settlement do **not**, so a shopper closing the tab cannot abandon a write mid-flight. |
| 4 | **Retry decision** | Client default `Retry`: `MaxRetries = 1`, `Delay` 500 ms, for every read. `CreateCustomer` and `CreateSubscription`: `new RequestOptions { MaxRetries = 0, Timeout = … }` on the call. |
| 5 | **Idempotency & ambiguous writes** | `CreateCustomer`: no key member; `reference` is documented unique, so a duplicate is refused with 422 → reconcile with `ReadCustomerByReference`. `CreateSubscription`: no key member; `reference` uniqueness `UNVERIFIED` → own claim first, reconcile with `FindSubscription`. A 422 on `CreateSubscription` is also followed by one `FindSubscription` on the sent reference before it is reported, in case the reference was already taken by our own earlier attempt. The injected `Idempotency-Key` header is not a key. |
| 6 | **Observability** | SDK request/response lines at `Information`, retries `Warning`, failures `Error` through the container's logger (PublicApi's default minimum is `Warning` outside Development, so request lines appear there only if category `MaxioAdvancedBillingClient.Http` is raised). Own logs: `Information` subscription created/reused (subscription id, plan handle); `Warning` outcome unknown, claim taken over, plan list cut short; `Error` provider 401/403, unknown family. The typed error bodies in scope carry **no correlation id**; log HTTP status, operation name, the claim key hash and the request's `BaseMessage.CorrelationId()`. |
| 7 | **Sensitive data** | `CreateCustomer` carries name and email; references contain the username. No card or bank fields are sent. `LogRequestBody`, `LogRequestHeaders`, `LogResponseHeaders` stay `false`; `LoggerFactory` is filled from the container, which disables the `MAXIO_ADVANCED_BILLING_LOG` variable. No form bodies in scope, so no deny-list additions; query values such as `reference` are masked by the SDK. Own logs hash the reference and never write the email. |
| 8 | **Environment selection** | Groups declared: `Production` and `Ebb`, each for `Us` and `Eu`. Scope touches **`Production` only**. Each deployment sets `Maxio:Subdomain` (US host) or `Maxio:BaseUrl` (EU host, proxy, mock). The SDK declares no sandbox environment: test and live are separated only by site subdomain and API key, so non-production deployments get the sandbox site's key and subdomain and automated tests use an unroutable `Maxio:BaseUrl` with a stub handler. |
| 9 | **Duplicate prevention under concurrency** | Both rows of **DUPLICATE CLAIMS**; stored in `CatalogContext`, refused by primary key on SQL Server and the in-memory provider alike. |
| 10 | **Partial results** | Plan list capped at 10 pages of 200; the plans result and response carry `Truncated: bool`. `ListCustomerSubscriptions` is not paged. |
| 11 | **Unknown outcomes** | Settled in the write's own `catch` by re-reading on the reference sent; if still unsettled, the claim row stays `Unknown` and the next POST or GET by that user settles it. Unknown means: `SdkConnectionException` (including `SdkTimeoutException`), `OperationCanceledException` from our own budget, any 5xx/408 `ApiException`, and a 2xx that is unreadable or whose `Subscription`/`Customer.Id` is null. A 4xx other than 408 — including one that arrives as `ResponseDeserializationException` — is a refusal. |
| 12 | **Missing local records** | No read starts from the claim table. `GET /api/my-subscriptions` and the duplicate check look the customer up at Maxio by reference: 404 → empty list; any other failure → error, never "none". After an in-memory restart the claim table is empty and `ListCustomerSubscriptions` still finds the live subscription. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | new claim table in `CatalogContext`; natural string primary key `customer:{customerReference}` (the reference is stored as its SHA-256); columns: status (`InFlight`/`Unknown`/`Completed`), reference, owner, plan handle, timestamp, version (EF concurrency token) | the primary key on insert (enforced by SQL Server and EF in-memory) | the claim store's `catch` on `SaveChangesAsync` for `DbUpdateException` / `ArgumentException`: detach the failed entity, load the row by key, rethrow if no row exists (the failure was not a duplicate). The caller then re-reads with `ReadCustomerByReference`. | `BillingClaimStore.TryAcquireAsync`, then `MaxioGateway.CreateCustomerAsync`; ordered by `ClaimedWriter.RunAsync`, called from `EnsureCustomerAsync` |
| `CreateSubscription` | same table; primary key `subscription:{subscriptionReference}` (D2) | the primary key on insert | same `catch`. The caller then polls the row for up to 10 s; on `Completed`, returns what `FindSubscription` gives for that reference; if still unsettled, answers `202`. | `BillingClaimStore.TryAcquireAsync`, then `MaxioGateway.CreateSubscriptionAsync`; ordered by `ClaimedWriter.RunAsync`, called from `SubscribeAsync` |

Claim lifecycle, both rows: **insert claim → SDK call → mark `Completed`**. Provider refusal → delete the row. `Completed` rows are **kept**, so a caller holding a stale subscription list computes the same `n` and is still refused. Then `FindSubscription` decides: live → return it; end-of-life → claim `n + 1` (at most 3 rounds); 404 → take over, once the claim is older than 2 minutes. A row left `InFlight`/`Unknown` longer than 2 minutes is re-read at Maxio first and, only on a genuine 404, taken over by updating the version and timestamp; a concurrent takeover fails with `DbUpdateConcurrencyException` and is treated as "someone else has it". The takeover re-sends the **same** reference.

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` (`PerPage = 200`; stop on a page shorter than 200) | 10 pages, plus the 12 s deadline (which fails the request rather than truncating) | `Truncated: bool` on the plans result and the `GET /api/subscription-plans` response; `SubscribeAsync` reads the same field and refuses to call a plan unknown when it is true | `MaxioGateway.ListPlansAsync` sets `SubscriptionPlanList.Truncated`; `SubscriptionPlanListEndpoint.HandleAsync` returns it |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference`: found → `Completed`, continue; 404 or failed → claim `Unknown`, answer `202`, no subscription write | customer reference (D1) | `catch (WriteOutcomeUnknownException)` in `ClaimedWriter.WriteAsync`; later `ClaimedWriter.RunAsync` and `MaxioSubscriptionBillingService.SettleAsync` | `ConnectionLostAfterMaxioCreatedTheCustomer_IsSettledByLookup`, `ConnectionLostBeforeMaxioCreatedTheCustomer_StaysPendingThenRecovers` |
| `CreateSubscription` | `FindSubscription`: found and owned by the caller → `Completed`, return it; 404 or failed → claim `Unknown`, answer `202`. Settled later by `SubscribeAsync` and by `GetSubscriptionsAsync`, the first by looking the reference up, the second by finding it in `ListCustomerSubscriptions`; `GetSubscriptionsAsync` reports the plan handles still unsettled in `pendingPlanHandles`. | subscription reference stored on the claim (D2) | same `catch`; later `ClaimedWriter.RunAsync` and `MaxioSubscriptionBillingService.SettleAsync` | `ConnectionLostAfterMaxioCreatedTheSubscription_IsSettledByLookup`, `ConnectionLostBeforeMaxioCreatedTheSubscription_StaysPendingThenRecovers`, `AnOutcomeThatCouldNotBeLookedUp_IsSettledByTheNextRead` |

## 6. Assumptions & Blockers

**Blockers:** none.

**Assumptions**

1. **Subscription `reference` uniqueness is `UNVERIFIED`.** The SDK source documents uniqueness only for customers. The plan does not rely on it: the claim is the guard. Residual gap: two PublicApi instances with *separate* in-memory databases share no claim store, so only a Maxio-side refusal would stop a cross-instance race. With SQL Server the gap does not exist.
2. **No-card signup is `UNVERIFIED` for each collection method.** The source says payment information may be required depending on the product, and that a card that cannot be charged stops creation when charges are due at signup. The plan sends the non-automatic method valid for the site's architecture because no payment method is captured. Sandbox run: the value chosen from the site flag was accepted, the subscription came back `active`.
3. **`handle%3A…` in the path**: confirmed on the sandbox, answered 200. The fallback was not needed or built.
4. **`Maxio:` has no environment key**, and the task fixes the key list, so `MAXIO_ENVIRONMENT` is not bound. The client selects the US host; an EU-hosted site is reached by setting `Maxio:BaseUrl`. If the sandbox variable names a non-US environment, set `Maxio:BaseUrl` in user-secrets.
5. **`planHandle` is required in the request**; no default plan is built in. A different plan is a separate subscription, and re-subscribing after end-of-life is allowed (as the main agent decided).
6. **`GET /api/my-subscriptions` shows every subscription of the caller's customer**, any state and any family, so a later catalog change cannot hide something the shopper pays for.
7. **Release after an unknown outcome assumes 2 minutes is long enough** for a write that landed to become visible to `FindSubscription`; Maxio's read-after-write timing is `UNVERIFIED`.
8. **The SDK reference is local to machines that have this plugin.** It is a `ProjectReference` into the plugin directory, not a NuGet package. `src/PublicApi/Dockerfile` and `.github/workflows/dotnetcore.yml` (both .NET 8 SDK, no plugin) will not build until the plugin is present, the path is re-pointed and a .NET 10 SDK is used. State this at hand-over; do not copy the SDK source into the repository.
9. ****The migration was not run against SQL Server.** It contains the new table only: `ef migrations add` also emitted column changes from model drift that predates this work, and those were left out** (no SQL Server); it is only checked by compiling it and comparing it with the model snapshot.
10. **Maxio may email the customer** on signup or invoicing, depending on site settings; the plan does not override `receives_invoice_emails`.
