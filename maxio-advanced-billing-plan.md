# Maxio Advanced Billing integration plan: subscriptions on `src/PublicApi`

SDK facts come from the SDK source shipped in the `maxio-advanced-billing` plugin. Paths in **source** cells are relative to `sdk/dotnet/` in that plugin; `S/` abbreviates `src/MaxioAdvancedBilling/`. No secret value appears here, only configuration key names.

## 1. Scope & sequence

| # | Step | Where (pattern exemplar to imitate) | SDK operations |
| --- | --- | --- | --- |
| 1 | `global.json`: `rollForward: latestMajor`. Add a `ProjectReference` from `src/Infrastructure/Infrastructure.csproj` to the plugin's `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` (relative path). `src/ApplicationCore` gets no SDK reference. | `src/Infrastructure/Infrastructure.csproj` | none |
| 2 | ApplicationCore: app-owned models (plan, subscription, subscribe result), a service interface, provider/plan exceptions, and the claim entity with a string primary key | `src/ApplicationCore/Interfaces/IBasketService.cs`, `src/ApplicationCore/Exceptions/DuplicateException.cs` | none |
| 3 | Infrastructure: claim table on `CatalogContext` with its EF configuration, a SQL Server migration, and a claim store | `src/Infrastructure/Data/Config/BasketConfiguration.cs`, `src/Infrastructure/Data/Migrations/` | none |
| 4 | Infrastructure: settings type bound to `Maxio:`, startup validation, client registration. Called from PublicApi `Program.cs` only, so the Web host never needs Maxio settings | `src/Infrastructure/Dependencies.cs` | client construction |
| 5 | Infrastructure: one gateway class fronting the SDK, holding the error ladder and the total time budget | `src/Infrastructure/Services/` | all below |
| 6 | `GET /api/subscription-plans` | `src/PublicApi/CatalogItemEndpoints/CatalogItemListPagedEndpoint.cs` | `ListProductsForProductFamily` |
| 7 | `POST /api/subscriptions`, in this order: (a) validate handle against the plan list; (b) ensure customer; (c) list the customer's subscriptions and return a held one; (d) claim; (e) create; (f) record | `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` | `ListProductsForProductFamily`, `ReadCustomerByReference`, `CreateCustomer`, `ListCustomerSubscriptions`, `CreateSubscription`, `FindSubscription` |
| 8 | `GET /api/my-subscriptions`: customer lookup, then that customer's subscriptions. No customer yet means an empty list, not an error | as step 6 | `ReadCustomerByReference`, `ListCustomerSubscriptions` |
| 9 | Hosted background sweep settling claims left unknown or in progress past their lease | registered with step 4 | `FindSubscription`, `ReadCustomerByReference` |
| 10 | `src/PublicApi/Middleware/ExceptionMiddleware.cs`: map the new exceptions to statuses. Its `else` branch currently writes `exception.Message` to the wire | that file | none |
| 11 | Tests (stub transport), then live verification on the sandbox | `tests/PublicApiIntegrationTests/CatalogItemEndpoints/CreateCatalogItemEndpointTest.cs`, `tests/IntegrationTests/Repositories/` | all |

### References and keys (application decisions the sequence depends on)

| Value | Definition | Why |
| --- | --- | --- |
| Customer reference | Fixed app prefix + SHA-256 hex (truncated to 32 chars) of the **normalized username** (`UserManager.NormalizeName`) | The Identity user id is a new GUID on every in-memory restart, so a reference built from it would create a second customer after a restart. The username is stable and is what `Basket.BuyerId`/`Order.BuyerId` already key on. The JWT name claim carries the casing the user *typed at login* (`IdentityTokenClaimService` echoes its argument), so an un-normalized value would also split one user into two. Hashing keeps the email out of URLs and claim keys. |
| Subscription reference | `{customerReference}:{planHandle}:{n}`; `n` = 1 + highest `n` already present among that customer's Maxio subscription `reference` values with this prefix (1 when none) | Racing requests compute the same value; a resubscribe after cancellation gets a new one. Rebuildable from Maxio alone after a restart. |
| Claim primary key | `customer:{customerReference}` / `subscription:{subscriptionReference}` | A primary key is refused by SQL Server and by EF InMemory; a unique index is not refused by InMemory. |

## 2. CONTRACT SHEET

> **Signatures are generated code, verbatim: each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.**
>
> **Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.**

All operations: Basic auth, server group `Production`, trailing parameters `RequestOptions? requestOptions = null, CancellationToken cancellationToken = default`, plus an `…AsResult` sibling. `RequestOptions` is `MaxioAdvancedBilling.Core.RequestOptions`.

### Operations

| Controller · signature | Request record + members | Body model + fields used | Response envelope + fields read | Error case | Pagination | source |
| --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies` · `ListProductsForProductFamily(ListProductsForProductFamilyRequest request, …)` · GET `/product_families/{product_family_id}/products.json` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: `ProductFamilyId: string, required` ("Either the product family's id or its handle prefixed with `handle:`") · `Page: int = 1` · `PerPage: int = 20` (max 200) · `IncludeArchived: bool?` (leave unset) · date filters/`Filter`/`Include` unused | none | `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>`; item `.Product` (`product`, required) is `MaxioAdvancedBilling.Models.Product`, fields below | **A** `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`: `TryGetString(out string?)` [404] · `TryGetRawError` [fallback] | manual `page`/`per_page`; no SDK helper; no total count returned | `map/operations/ProductFamilies.md`, `S/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`, `S/Models/Product.cs` |
| `client.Customers` · `ReadCustomerByReference(ReadCustomerByReferenceRequest request, …)` · GET `/customers/lookup.json?reference=` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`: `Reference: string, required` | none | `MaxioAdvancedBilling.Models.CustomerResponse`; `.Customer` (`customer`, required) is `MaxioAdvancedBilling.Models.Customer`: `Id (id): int?`, `Reference (reference): string?`, `Email (email): string?` | **B** `ApiException<RawError>`. "No such customer" is an error status (`StatusCode` 404), not a null | none ("will return a single match") | `map/operations/Customers.md`, `S/Models/Customer.cs` |
| `client.Customers` · `CreateCustomer(CreateCustomerOperationRequest request, …)` · POST `/customers.json` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest`: `Body: CreateCustomerRequest?` | `MaxioAdvancedBilling.Models.CreateCustomerRequest`: `Customer (customer): CreateCustomer, required` → `MaxioAdvancedBilling.Models.CreateCustomer`: `FirstName (first_name): string, required` · `LastName (last_name): string, required` · `Email (email): string, required` · `Reference (reference): string?` **always set**. Address, organization, tax, locale fields left out | `CustomerResponse` as above | **A** `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`: `TryGetCustomerErrorResponseModel(out CustomerErrorResponseModel?)` [422] · `TryGetRawError` [fallback] | n/a | `map/operations/Customers.md`, `S/Models/CreateCustomer.cs` |
| `client.Customers` · `ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, …)` · GET `/customers/{customer_id}/subscriptions.json` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest`: `CustomerId: int, required` | none | `IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>`; item `.Subscription` (`subscription`) is **nullable** `MaxioAdvancedBilling.Models.Subscription`, fields below | **B** `ApiException<RawError>` | none offered; documented as "Lists all subscriptions that belong to a customer" | `map/operations/Customers.md`, `S/Models/SubscriptionResponse.cs` |
| `client.Subscriptions` · `CreateSubscription(CreateSubscriptionOperationRequest request, …)` · POST `/subscriptions.json` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest`: `Body: CreateSubscriptionRequest?` (only member; **no key-shaped member**) | `MaxioAdvancedBilling.Models.CreateSubscriptionRequest`: `Subscription (subscription): CreateSubscription, required` → `MaxioAdvancedBilling.Models.CreateSubscription`, fields below | `SubscriptionResponse`; `.Subscription` nullable | **A** `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`: `TryGetErrorListResponseModel(out ErrorListResponseModel?)` [422] · `TryGetRawError` [fallback] | n/a | `map/operations/Subscriptions.md`, `S/Models/CreateSubscription.cs` |
| `client.Subscriptions` · `FindSubscription(FindSubscriptionRequest request, …)` · GET `/subscriptions/lookup.json?reference=` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest`: `Reference: string?` (always set it) | none | `SubscriptionResponse`; `.Subscription` nullable | **A** `ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`: `TryGetNoContent(out RawError?)` [404] · `TryGetRawError` [fallback] | none | `map/operations/Subscriptions.md`, `S/Errors/FindSubscriptionError.cs` |

### `CreateSubscription` body fields

Nothing on this model is marked `required`; the docs tie these to acceptance.

| Field (wire): type | Set? | Documented rule |
| --- | --- | --- |
| `ProductHandle (product_handle): string?` | yes | "Required, unless a `product_id` is given instead"; the docs recommend the handle over the id |
| `CustomerId (customer_id): int?` | yes | "Required, unless a `customer_reference` or a set of `customer_attributes` is given" |
| `Reference (reference): string?` | yes | "The reference value (provided by your app) for the subscription itself." **No uniqueness guarantee is documented** |
| `PaymentCollectionMethod (payment_collection_method): MaxioAdvancedBilling.Models.Enums.CollectionMethod?` | yes, unless the plan requires a payment method | Legacy Statements sites accept `invoice`, `automatic`; Relationship Invoicing sites accept `remittance`, `automatic`, `prepaid`. No default is documented; live, omitting it was refused with 422 "No payment method was on file". See §6 |
| `DeferSignup (defer_signup): bool? = false`, `DunningCommunicationDelayEnabled (dunning_communication_delay_enabled): bool? = false` | default is sent | Both carry initializers, so they are on the wire even when you set neither |

Doc-named fields deliberately left out: `product_id`, price point fields, `customer_reference`, `customer_attributes`, every payment-profile/card/bank attribute, `next_billing_at`, `initial_billing_at`, `calendar_billing`, `coupon_codes`, `components` (the metered component is not part of the subscribe flow), `currency`, `agreement_acceptance` (Maxio Payments only). Payment information "may be required … depending on the options for the Product".

### Response fields read

| Model | Field (wire): type | Meaning / use | source |
| --- | --- | --- | --- |
| `Product` | `Handle (handle): string?`, `Name (name): string?`, `Description (description): string?`, `Id (id): int?` | A product with a null/blank handle cannot be offered; skip it | `S/Models/Product.cs` |
| `Product` | `PriceInCents (price_in_cents): long?` | "The product price, in integer cents" | same |
| `Product` | `Interval (interval): int?`, `IntervalUnit (interval_unit): MaxioAdvancedBilling.Models.Enums.IntervalUnit?` | 1 + `month` = monthly | same |
| `Product` | `RequireCreditCard (require_credit_card): bool?` | "controls whether a payment profile is required"; expose it on the plan | same |
| `Product` | `ArchivedAt (archived_at): DateTimeOffset?` | Drop non-null ones even though archived products are not requested | same |
| `Product` | no currency field exists | Do not label plan prices with a hard-coded currency | same |
| `Subscription` | `Id (id): int?`, `Reference (reference): string?`, `Product (product): Product?` | `product` can be null on sites with the new Catalog experience | `S/Models/Subscription.cs` |
| `Subscription` | `State (state): MaxioAdvancedBilling.Models.Enums.SubscriptionState?` | table below | same |
| `Subscription` | `ProductPriceInCents (product_price_in_cents): long?` | Recurring amount *of this subscription*, may differ from the product's current price: use it, falling back to `Product.PriceInCents` | same |
| `Subscription` | `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?` | "when the next regularly scheduled attempted charge will occur". **This is the next billing date**: the `UpdateSubscription` remarks name it as the field that shows a changed `next_billing_at`. The response has no `next_billing_at` | same, `S/Api/Subscriptions.cs` |
| `Subscription` | `NextAssessmentAt (next_assessment_at): DateTimeOffset?` | When payment "will be tried or retried"; tracks the above but moves to the retry time after a failed renewal. Fallback only | same |
| `Subscription` | `Currency (currency): string?`, `CancelAtEndOfPeriod (cancel_at_end_of_period): bool?`, `CanceledAt (canceled_at): DateTimeOffset?` | Report no next billing date for an ended subscription or one cancelling at period end | same |

### Enums

Namespace `MaxioAdvancedBilling.Models.Enums`; all are `OpenStringEnum<T>`, not C# enums.

| Enum | Member = wire value | source |
| --- | --- | --- |
| `SubscriptionState`, treated as **ended** (does not block a new subscribe) | `Canceled`=`canceled` · `Expired`=`expired` · `FailedToCreate`=`failed_to_create` · `TrialEnded`=`trial_ended` | `S/Models/Enums/SubscriptionState.cs`, `S/Models/Subscription.cs` |
| `SubscriptionState`, treated as **held** (re-subscribe returns it) | `Active`=`active` · `Trialing`=`trialing` · `Assessing`=`assessing` · `Pending`=`pending` · `Paused`=`paused` · `PastDue`=`past_due` · `SoftFailure`=`soft_failure` · `Unpaid`=`unpaid` · `OnHold`=`on_hold` · `Suspended`=`suspended` · `AwaitingSignup`=`awaiting_signup` · **null or any undeclared value** | same. The docs file `on_hold` and `suspended` under End of Life but say both can resume, so a second subscription would double-bill |
| `CollectionMethod` | `Automatic`=`automatic` · `Remittance`=`remittance` · `Prepaid`=`prepaid` · `Invoice`=`invoice` | `S/Models/Enums/CollectionMethod.cs` |
| `IntervalUnit` | `Day`=`day` · `Month`=`month` | `S/Models/Enums/IntervalUnit.cs` |

### Error payloads

| Type | Shape | source |
| --- | --- | --- |
| `MaxioAdvancedBilling.Models.ErrorListResponseModel` (create subscription 422) | `Errors (errors): IReadOnlyList<string>, required` | `S/Models/ErrorListResponseModel.cs` |
| `MaxioAdvancedBilling.Models.CustomerErrorResponseModel` (create customer 422) | `Errors (errors): MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse?`: `TryGetCustomerError(out CustomerError?)` (`Customer (customer): string?`) · `TryGetListOfString(out IReadOnlyList<string>?)` · `TryGetUnknown(out JsonElement)` | `S/Models/AnyOf/ErrorsCustomerErrorResponse.cs`, `S/Models/CustomerError.cs` |
| Product list 404 | The SDK parses the body **as a JSON string**. A 404 with an empty, object or HTML body therefore throws `ResponseDeserializationException` (status 404), not the typed error. Handle both as "configured product family not found": a deployment fault, not the caller's 404 | `S/Errors/ListProductsForProductFamilyError.cs` |
| Exceptions | `MaxioAdvancedBilling.Core.Exceptions`: `SdkException` → `ApiException` (`StatusCode`, `Headers`) → `ApiException<TError>` / `ResponseDeserializationException`; `SdkConnectionException` → `SdkTimeoutException`; `AuthSchemeException`. `RawError` is in `MaxioAdvancedBilling.Core.ErrorResponse` | `sdk-map.md` |

### Uniqueness and idempotency, as documented

| Question | Answer | source |
| --- | --- | --- |
| Customer `reference` unique? | **Yes, documented**: "you can only create one customer for a given reference value"; "must be unique". A duplicate is rejected with a validation error (422) | `S/Api/Customers.cs` (`CreateCustomer` remarks) |
| Subscription `reference` unique? | **Not documented.** `FindSubscription` only says "Finds a subscription by its reference". Never rely on the provider refusing a duplicate | `S/Models/CreateSubscription.cs`, `S/Api/Subscriptions.cs` |
| Duplicate/uniqueness token on subscription create? | **None** in the request record, body model or remarks | same |
| `Idempotency-Key` header | Sent on every POST, but filled with a fresh GUID per call. Not a key | `S/Api/Subscriptions.cs` |

### Client construction, auth, server node

| Fact | Value | source |
| --- | --- | --- |
| Registration | `services.AddMaxioAdvancedBillingClient(Action<MaxioAdvancedBillingClientOptions>? configure = null)` returns `IHttpClientBuilder`; `TryAddSingleton`; `configure` runs once, at first resolve | `S/ServiceCollectionExtensions.cs` |
| Named client constant (test seam) | `MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName` | same |
| Credential | `options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username, Password }`; username = the API key (`Maxio:ApiKey`), password = the literal `x`. Null falls back to SDK-named environment variables, so always set it in code | `S/MaxioAdvancedBillingClientOptions.cs`, `sdk-map.md` |
| Environment | `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (SDK default) or `.Eu`; captured at construction | `S/Servers/ServerEnvironment.cs` |
| From subdomain | `options.Server.Production.Us.Site = {Maxio:Subdomain}`; template `https://{site}.chargify.com`; the SDK's default site is the literal `subdomain`, so an unset value calls a wrong host instead of failing | `S/Servers/ProductionOptions.cs` |
| Verbatim override | `options.Server.Production.Us.BaseUrl = {Maxio:BaseUrl}` when non-blank. Only `{site}` is substituted (absent from a literal URL); one or more trailing `/` are trimmed and the operation path is appended, so a path prefix survives | same, `S/Core/Models/UrlTemplate.cs`, `S/Core/UriFactory.cs` |
| Path escaping | Path values are percent-encoded: the wire shows `/product_families/handle%3A{handle}/products.json` | `S/Core/TemplateParamsFactory.cs` |
| Options/retry defaults | `Timeout` 100 s; `Retry.MaxRetries` 3, `Delay` 1 s (`MaxioAdvancedBilling.Core.Configuration.RetryOptions`) | `sdk-map.md` |
| Target frameworks | `net10.0;netstandard2.0`, `LangVersion 14`: these `net8.0` projects consume the `netstandard2.0` build, and compiling it needs a .NET 10 SDK. It brings `Microsoft.Extensions.*` and `System.Text.Json` 10.x transitively | `S/MaxioAdvancedBilling.csproj`, `Directory.Packages.props` |

### Unverified: code defensively

| Fact only live traffic settles | Directive | source |
| --- | --- | --- |
| Server accepts the percent-encoded `handle%3A…` path segment | First live call to make. If refused, resolve the id through `client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), …)` by matching `handle`, and pass the id | verified live on the sandbox |
| Create succeeds with no payment profile and no collection method, on plans where a payment method is not required | **No**: 422. With `remittance` it succeeds. `MaxioBillingGateway.GetCardlessCollectionMethodAsync` picks the value from `client.Sites.ReadSite()` (Case B, returns `SiteResponse`) | verified live on the sandbox |
| Duplicate subscription `reference` behaviour | On any 422 from `CreateSubscription`, run `FindSubscription` for the reference first; if found, settle as success; only otherwise surface the 422 | `UNVERIFIED` |
| Lookup-by-reference misses answer 404 | Treat only status 404 as absence; every other status and any unreadable body is a failure, never "not found" | verified live on the sandbox |
| 422 bodies match the typed models | Catch `ResponseDeserializationException` and keep its status; the reasons are lost, so return a generic rejection text | `UNVERIFIED` |
| `Subscription`, `Customer.Id`, `State`, `Product` populated on 2xx | All nullable: a 2xx create with no subscription is an unknown outcome to re-read, not a success or a failure | `UNVERIFIED` |
| `defer_signup`/`dunning_communication_delay_enabled` accepted as `false` on every site | If a site rejects them, set them to `null` explicitly | `UNVERIFIED` |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The caller's plan handle must be one this application offers: a non-archived product, with a handle, of the family `Maxio:ProductFamilyHandle` | `CreateSubscription` ← `ListProductsForProductFamily` | The subscribe method of the billing service, step 7(a), before any claim or write: exact ordinal match against the same plan list `GET /api/subscription-plans` returns, then send the catalog's own `handle`. No match → 400. If the list was cut short, no match → 503, because absence is unproven |
| The customer id subscribed must be the caller's own | `CreateSubscription` ← `ReadCustomerByReference` / `CreateCustomer` | Same method, step 7(b): the id comes only from the response for the reference derived from the token; the request body has no customer or user member |
| Subscriptions returned must be the caller's own | `ListCustomerSubscriptions` ← `ReadCustomerByReference` | The my-subscriptions method: `CustomerId` comes only from that lookup |
| The reference re-read must be the one sent | `FindSubscription` ← `CreateSubscription` | The claim row stores the reference before the create; the failing write's `catch` and the sweep read it from there |

## 3. Trap notes

| Step | Hazard |
| --- | --- |
| 4 | A missing or blank setting surfaces far from its cause, and one of the possible checks runs too late to stop the host. **MUST load `maxio-advanced-billing:dotnet-authentication`** |
| 4 | The registered client is long-lived in a way that defeats `IHttpClientFactory`'s usual handler rotation, so a provider failover can strand the app. **MUST load `maxio-advanced-billing:dotnet-client-initialization`** |
| 4 | What `Timeout` bounds is not what its name suggests, and the defaults allow a very long request. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 4 | Server options and `Environment` are read at different times; a base URL set on the wrong node is ignored silently. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 5 | Every operation has its own error type; naming a neighbour's compiles and never matches. **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| 5 | Some provider 4xx statuses are not the caller's fault and must not reach them unchanged. **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| 5 | Passing a cancellation token positionally does not go where you expect. **MUST load `maxio-advanced-billing:dotnet-calling-endpoints`** |
| 6 | A page loop that trusts the provider to end it can spin; one that stops early can return a wrong answer that looks complete. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 6–8 | State and interval-unit values do not behave like C# enums in branching, and new server values can arrive. **MUST load `maxio-advanced-billing:dotnet-models`** |
| 7 | Validation attributes on SDK models look like client-side guards. **MUST load `maxio-advanced-billing:dotnet-models`** |
| 7 | Some statuses cause a POST to be sent more than once by default. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 7 | A create that throws may have succeeded, and more than one exception family (including your own budget expiring) means that. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** and **`maxio-advanced-billing:dotnet-error-handling`** |
| 5, 7 | SDK logging can be switched on, bodies included, from outside the code in some setups. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 11 | A captured request's body is unreadable once the call returns, and retries distort request counts and test duration. **MUST load `maxio-advanced-billing:dotnet-testing`** |

Repo hazards (not SDK contracts; confirm with a test):

- EF InMemory reports a duplicate primary key with a **different exception type** than SQL Server (`ArgumentException` rather than `DbUpdateException`), and a failed insert leaves the entity tracked in the context. Use a fresh context/scope per claim attempt and pin the InMemory refusal with a test.
- `WebApplicationFactory` boots PublicApi as Development, so it loads user-secrets: without overrides the test suite could call the real sandbox. Startup validation also makes the existing PublicApi tests fail to boot when `Maxio:*` is absent. Give test hosts dummy `Maxio:*` values and a stub primary handler on `HttpClientName`.
- `src/PublicApi/appsettings.json` sets the default log level to `Warning`, which hides the SDK's `Information` request line used in the first live check.

## 4. REQUIRED READING: load all before implementation starts

| Skill | Step it governs |
| --- | --- |
| `maxio-advanced-billing:dotnet-client-initialization` | 4: registration, lifetime |
| `maxio-advanced-billing:dotnet-authentication` | 4: credential and startup check |
| `maxio-advanced-billing:dotnet-configuration-resilience` | 4–9: base URL, retries, budgets, paging, unknown outcomes, logging |
| `maxio-advanced-billing:dotnet-calling-endpoints` | 5–9: request records and responses |
| `maxio-advanced-billing:dotnet-models` | 5–9: enums, unions, nullability |
| `maxio-advanced-billing:dotnet-error-handling` | 5–10: catch ladder and caller-facing mapping |
| `maxio-advanced-billing:dotnet-testing` | 11: stub seam, failed connections |

**Hazard row:** a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | **Credential fail-fast** | `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, `Maxio:BaseUrl` are bound from `IConfiguration` to one settings type, validated with a `Validate(…)` delegate plus `ValidateOnStart()`. PublicApi refuses to start when `ApiKey` or `ProductFamilyHandle` is blank, when `Subdomain` is blank **and** `BaseUrl` is blank, or when `BaseUrl` is set but is not an absolute http/https URI. The Basic password is the constant `x`, so it cannot be missing. Messages name the key, never a value. `BasicAuth` is always assigned in code, so the SDK's own environment variables never supply it. |
| 2 | **Secret sourcing & rotation** | Development: .NET user-secrets on the PublicApi project (`UserSecretsId` already exists), filled from the environment variables the task names. Deployed: any `IConfiguration` source, e.g. `Maxio__ApiKey`. The options object is built once, at first resolve, and captured in the singleton: **a rotated key needs a restart**, which is accepted. |
| 3 | **Total timeout budget** | The caller waits at most about **40 s**: 30 s for the whole endpoint operation, all SDK calls and any wait on another request's claim included, enforced by one deadline token created in the gateway/service and passed to every call; plus at most 10 s for the settling re-read after an ambiguous write, on its own token. Per attempt `Timeout` = 10 s; GETs `MaxRetries` = 2 with `Delay` 500 ms. Reads also link the request's abort token; once a claim is taken, the write and its settlement do **not**, so a disconnecting client cannot abandon a write midway. |
| 4 | **Write-retry ownership** | The SDK may resend neither write. `CreateCustomer` and `CreateSubscription` are called with `RequestOptions { MaxRetries = 0 }` (by default a POST is resent on 408, 425, 429 and 503). `POST` is not added to `IdempotentMethods`. |
| 5 | **Idempotency & ambiguous writes** | `CreateCustomer`: key = `Reference`, documented unique; reconcile with `ReadCustomerByReference`. `CreateSubscription`: **no provider key exists** (`Reference` has no documented uniqueness); protected by the local claim, reconciled with `FindSubscription`. The auto-sent `Idempotency-Key` header is not relied on. |
| 6 | **Observability** | `Information`: write completed, claim settled. `Warning`: failed or refused provider calls, unknown outcome recorded, plan list cut short, claim that could not be updated. `Error`: 401/403, missing product family, unreadable or incomplete bodies, sweep failure. Gateway lines carry the operation and HTTP status, guard lines the claim key; that key contains the reference, which is findable in Maxio, so it is the cross-system correlator. The error bodies in scope carry no correlation id. |
| 7 | **Sensitive data** | Yes: `CreateCustomer` carries name and email. `LogRequestBody`, `LogRequestHeaders` and `LogResponseHeaders` stay off. `AddMaxioAdvancedBillingClient` fills `LoggerFactory` from the container, so the `MAXIO_ADVANCED_BILLING_LOG` variable is ignored; keep that registration path. No form bodies, so no deny-list entries. Own logs never contain the email, username, API key or provider bodies. No card or bank data is in scope. |
| 8 | **Environment selection** | Two SDK server groups: `Production` (`Us` `https://{site}.chargify.com`, `Eu` `https://{site}.ebilling.maxio.com`) and `Ebb` (event ingestion). Scope touches **only `Production`**, on `ServerEnvironment.Us`. Each deployment sets `Maxio:Subdomain`, or `Maxio:BaseUrl`, which wins; an EU-hosted site is reached through `Maxio:BaseUrl`. The SDK declares no sandbox environment: test traffic is separated by site, so development uses the sandbox site's subdomain and key, and automated tests use a stub handler with dummy settings. |
| 9 | **Duplicate prevention under concurrency** | Both writes have a row in DUPLICATE CLAIMS. A claim has a status (in progress / unknown / completed), a UTC lease and a concurrency token. Lease = 2 minutes, above the 40 s budget. A refused caller waits within its budget for the holder's result and returns that subscription; if still unsettled, 202 with a "pending" status and no subscription. An expired claim is re-read first and only then taken over, atomically through the concurrency token. |
| 10 | **Partial results** | `ListProductsForProductFamily`: `isTruncated` on the plans result and response (see PAGED READS). `ListCustomerSubscriptions` offers no paging and is documented to return all. |
| 11 | **Unknown outcomes** | Settled in the write's own `catch` by re-reading the reference; if still not visible, the claim is marked unknown and the hosted sweep settles it (see UNKNOWN OUTCOMES). Unknown covers connection failure, timeout, own budget expiry, provider 408/5xx, and a 2xx that is unreadable or has no subscription. |

### DUPLICATE CLAIMS

Order: **claim → SDK call → record the result**. A definite refusal (4xx other than 408) releases the claim after the 422 re-read shows nothing was created.

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | New claim table on `CatalogContext`, string primary key `customer:{customerReference}` | Primary-key violation on the claim's own `SaveChanges`, before the SDK call (Maxio's unique `reference` stands beside it) | The `catch` around that insert in the claim store, for the SQL Server and the EF InMemory duplicate-key exceptions; it returns "not acquired", and the caller then waits for the customer by reference | `BillingClaimStore.TryAcquireAsync`, then `MaxioBillingGateway.CreateCustomerAsync` (both run by `BillingWriteGuard.RunAsync`) |
| `CreateSubscription` | Same table, string primary key `subscription:{subscriptionReference}` | Primary-key violation on the claim's own `SaveChanges`, before the SDK call | The same `catch` in the claim store; the caller then waits for the holder's recorded result or answers 202 pending | `BillingClaimStore.TryAcquireAsync`, then `MaxioBillingGateway.CreateSubscriptionAsync` (both run by `BillingWriteGuard.RunAsync`) |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` (`PerPage` 200; ends on a page with fewer than 200 items) | 10 pages (2,000 products) and the 30 s operation deadline (expiry throws, it does not truncate) | `isTruncated` (bool) on the service's plan-list result and on the `GET /api/subscription-plans` response; subscribe answers 503 rather than "unknown plan" when it is true and the handle was not found | `MaxioBillingGateway.ListPlansAsync` sets `SubscriptionPlanList.IsTruncated`; `SubscriptionPlanListEndpoint.HandleAsync` copies it to `ListSubscriptionPlansResponse.IsTruncated` |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference` | The customer reference sent as `reference` | the last `catch` of `BillingWriteGuard.WriteAsync` (re-read, else `Unknown`), then `BillingWriteGuard.SettleAbandonedAsync`, run by `BillingClaimSweeper` | `SubscriptionEndpointsTest.FindsAWriteThatLandedAlthoughItsAnswerWasLost` and `.KeepsAnUnknownOutcomePendingUntilItIsSettled`, `Customers` rows |
| `CreateSubscription` | `FindSubscription` | The subscription reference sent as `reference`, stored on the claim row | the last `catch` of `BillingWriteGuard.WriteAsync` (re-read, else `Unknown`), then `BillingWriteGuard.SettleAbandonedAsync`, run by `BillingClaimSweeper` | `SubscriptionEndpointsTest.FindsAWriteThatLandedAlthoughItsAnswerWasLost` and `.KeepsAnUnknownOutcomePendingUntilItIsSettled`, `Subscriptions` rows |

Each test stubs a transport exception on the POST and covers both branches: the re-read finds the record (success, exactly one POST sent), and it finds nothing (claim recorded unknown, then settled by the sweep, no second POST inside the lease).

Sweep rule: found → completed; not found and lease expired → claim removed so the user can subscribe again; re-read failed → left for the next pass. On SQL Server the claim survives a restart. On InMemory it does not, and the plan-held check against `ListCustomerSubscriptions` covers that case.

## 6. Assumptions & Blockers

**Blockers:** none.

**Assumptions**

1. **Payment collection method is chosen per site.** Omitting it was refused live, so for plans that need no payment method the gateway reads `Site.RelationshipInvoicingEnabled` once and sends `Remittance`, or `Invoice` when it is false (`MaxioBillingGateway.GetCardlessCollectionMethodAsync`). If the site cannot be read it sends `Remittance`: a wrong value can only be refused. Plans that require a payment method are listed with `requiresPaymentMethod: true`; subscribing to one surfaces Maxio's 422.
2. **User identity is the normalized username, not the Identity id** (reason in §1). Consequence: a changed username would map to a new Maxio customer. No code in this repo changes usernames; `ManageController` changes only the email.
3. **Names for the Maxio customer.** `first_name` and `last_name` are required and `ApplicationUser` has neither. Use the email's local part as first name and a fixed non-blank placeholder as last name.
4. **One held subscription per plan, not per user.** A user may hold two different plans at once; plan switching and cancellation endpoints are out of scope.
5. **`planHandle` is mandatory** in the subscribe request. "Default subscribe target" is read as demo guidance; defaulting to a named plan would hard-code a catalog value. Blank or unknown → 400.
6. **Statuses** (`CreateSubscriptionEndpoint`, `ExceptionMiddleware`): created → 201; plan already held → 200 with the existing subscription; claim still in progress or outcome unknown → 202 with a pending status, never a failure (the claim row and the sweep settle it); unknown plan → 400; provider refusal → 422; provider 401/403 and missing family → 502; provider 429, provider 5xx on a read, transport failure and expired budget → 503.
7. **All three endpoints require a JWT**, including the plan list: the task describes the capability as JWT-authenticated and the shopper as logged in.
8. **`MAXIO_ENVIRONMENT` is not read.** It is not one of the four bound keys; `Us` is used, and `Maxio:BaseUrl` covers any other host.
9. **The SDK project reference is machine-local.** The build works only where the plugin sits at the same relative path. The GitHub workflow and `src/PublicApi/Dockerfile` (both on .NET 8 SDK, without the plugin) cannot build the solution as is. Say this in the handover; do not copy the SDK source into the repo.
