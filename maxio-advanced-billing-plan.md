# Maxio Advanced Billing plan: subscription billing on `src/PublicApi`

Source paths are relative to the plugin's SDK root, `sdk/dotnet/`. `SRC` means `src/MaxioAdvancedBilling`.
"Probed" means the shipped SDK source or EF Core 8.0.2 was run against a stub handler in a scratch project while planning. No live Maxio call was made.

## 1. Scope & sequence

| # | Step | Maxio operations |
| --- | --- | --- |
| 1 | `global.json` rolls forward (`latestMajor`). `src/Infrastructure` gets a `ProjectReference` to `SRC/MaxioAdvancedBilling.csproj`, in place in the plugin. | none |
| 2 | Settings bound from section `Maxio` (4 keys only), validated at startup. SDK client registered by an extension method that **only `src/PublicApi/Program.cs`** calls (see T3). | none |
| 3 | ApplicationCore: provider-neutral billing interface, result models, one provider exception type with a failure kind. No SDK type leaves Infrastructure. | none |
| 4 | Claim store: new entity + config in `src/Infrastructure/Data/Config`, `DbSet` on `CatalogContext`, a migration in `src/Infrastructure/Data/Migrations`. | none |
| 5 | List plans: page through the products of the configured family, drop archived ones and ones without a handle, add the site currency when it can be read. | `ListProductsForProductFamily`, `ReadSite` |
| 6 | Ensure customer: claim, look up by reference, create if absent, settle races and unknown outcomes by reference. | `ReadCustomerByReference`, `CreateCustomer` |
| 7 | Subscribe: validate plan (step 5), claim, ensure customer (step 6), read existing subscriptions, compute reference and save it on the claim, create, record. | `ListCustomerSubscriptions`, `CreateSubscription`, `FindSubscription` |
| 8 | Sweep: a hosted service that settles `Unknown` and lease-expired claims by re-reading Maxio. | `FindSubscription`, `ReadCustomerByReference` |
| 9 | My subscriptions: look up customer; 404 gives an empty list; else list its subscriptions. | `ReadCustomerByReference`, `ListCustomerSubscriptions` |
| 10 | Endpoints `GET api/subscription-plans`, `POST api/subscriptions`, `GET api/my-subscriptions`. Imitate `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs`. Extend `src/PublicApi/Middleware/ExceptionMiddleware.cs`. | none |
| 11 | Tests on the `HttpClient` stub seam, then a live sandbox smoke run that settles every `UNVERIFIED` row. | all above |

The metered component `api-call` is not used: the request asks only for plans and subscribing.

## 2. CONTRACT SHEET

**WARNING: signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.**

**WARNING: every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.**

Every signature below continues with `, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` (`MaxioAdvancedBilling.Core.RequestOptions`). All use `options.BasicAuth` and server group `Production`. Every operation also has a no-throw `{Operation}AsResult` sibling returning `MaxioAdvancedBilling.Core.Models.ApiResult<TResponse, TError>`.

### Operations

| Operation · route | Signature | Request record + members | Body model + fields | Response + fields read | Error case | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies.ListProductsForProductFamily` · `GET /product_families/{product_family_id}/products.json` | `ListProductsForProductFamily(ListProductsForProductFamilyRequest request` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: `ProductFamilyId: string, required` (numeric id, or the handle prefixed `handle:`) · `Page: int = 1` (`page`) · `PerPage: int = 20, max 200` (`per_page`) · `IncludeArchived: bool?` (`include_archived`). Left out: `DateField`, `Filter`, start/end dates, `Include`. | none | `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>`, each `Product: MaxioAdvancedBilling.Models.Product, required`; fields below | **A** `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`: `TryGetString(out string?)` [404] · `TryGetRawError` [fallback]. **A 404 whose body is not a JSON string (empty, HTML, object) is a `ResponseDeserializationException` with `StatusCode` 404, not the typed error (probed).** | No SDK helper: loop `Page` yourself. "If there are no results to return, then an empty result set will be returned." | `map/operations/ProductFamilies.md`; request record; `SRC/Errors/ListProductsForProductFamilyError.cs` |
| `client.Customers.ReadCustomerByReference` · `GET /customers/lookup.json` | `ReadCustomerByReference(ReadCustomerByReferenceRequest request` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`: `Reference: string, required` (`reference`) | none | `MaxioAdvancedBilling.Models.CustomerResponse` → `Customer, required` → `Id (id): int?`, `Reference (reference): string?` | **B** `ApiException<RawError>`; absent customer = `StatusCode` 404 | none ("It will return a single match") | `map/operations/Customers.md`; `SRC/Api/Customers.cs` |
| `client.Customers.CreateCustomer` · `POST /customers.json` | `CreateCustomer(CreateCustomerOperationRequest request` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest`: `Body: CreateCustomerRequest?` (always set it) | `MaxioAdvancedBilling.Models.CreateCustomerRequest` → `Customer (customer): MaxioAdvancedBilling.Models.CreateCustomer, required` → `FirstName (first_name): string, required` · `LastName (last_name): string, required` · `Email (email): string, required` · `Reference (reference): string?` **always send**. Left out: `CcEmails`, `Organization`, address, `Phone`, `Locale`, tax/VAT, `ParentId`, `SalesforceId`, `BrandingThemeId`. | `CustomerResponse` as above | **A** `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`: `TryGetCustomerErrorResponseModel(out CustomerErrorResponseModel?)` [422] · `TryGetRawError` [fallback]. Payload shape below. | n/a | `map/operations/Customers.md`; `SRC/Models/CreateCustomer.cs` |
| `client.Customers.ListCustomerSubscriptions` · `GET /customers/{customer_id}/subscriptions.json` | `ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest`: `CustomerId: int, required` | none | `IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>`, each `Subscription: MaxioAdvancedBilling.Models.Subscription?` (**nullable envelope**); fields below | **B** `ApiException<RawError>` | none: no page inputs; doc says "Lists all subscriptions that belong to a customer" | `map/operations/Customers.md`; `SRC/Api/Customers.cs` |
| `client.Subscriptions.CreateSubscription` · `POST /subscriptions.json` | `CreateSubscription(CreateSubscriptionOperationRequest request` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest`: `Body: CreateSubscriptionRequest?` (always set it) | `MaxioAdvancedBilling.Models.CreateSubscriptionRequest` → `Subscription (subscription): MaxioAdvancedBilling.Models.CreateSubscription, required`; fields below | `MaxioAdvancedBilling.Models.SubscriptionResponse` → `Subscription?`. **A 2xx `{}` yields `Subscription == null` with no exception (probed): treat it as an unknown outcome.** | **A** `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`: `TryGetErrorListResponseModel(out ErrorListResponseModel?)` [422], `Errors (errors): IReadOnlyList<string>, required` · `TryGetRawError` [fallback]. **A 422 whose `errors` is an object is a `ResponseDeserializationException` with `StatusCode` 422 (probed): still a refusal, with a generic message.** | n/a | `map/operations/Subscriptions.md`; `SRC/Models/CreateSubscription.cs` |
| `client.Subscriptions.FindSubscription` · `GET /subscriptions/lookup.json` | `FindSubscription(FindSubscriptionRequest request` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest`: `Reference: string?` (`reference`), always send | none | `SubscriptionResponse` → `Subscription?` | **A** `ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`: `TryGetNoContent(out RawError?)` [404 = no such reference] · `TryGetRawError` [fallback] | none | `map/operations/Subscriptions.md` |
| `client.Sites.ReadSite` · `GET /site.json` | `ReadSite(` (takes **no** request record) | none | none | `MaxioAdvancedBilling.Models.SiteResponse` → `Site, required` → `Currency (currency): string?`, `RelationshipInvoicingEnabled (relationship_invoicing_enabled): bool?` | **B** `ApiException<RawError>` | none | `map/operations/Sites.md`; `SRC/Models/Site.cs` |

### `CreateSubscription` body

| Field (wire): type | Decision | Source |
| --- | --- | --- |
| `ProductHandle` (`product_handle`): `string?` | Send. "Required, unless a `product_id` is given instead." Use the handle exactly as step 5 returned it. | `SRC/Models/CreateSubscription.cs` |
| `CustomerId` (`customer_id`): `int?` | Send. "Required, unless a `customer_reference` or a set of `customer_attributes` is given." **Never send `CustomerAttributes`: it creates a new customer.** | same |
| `Reference` (`reference`): `string?` | Send. "The reference value (provided by your app) for the subscription itself." | same |
| `PaymentCollectionMethod` (`payment_collection_method`): `CollectionMethod?` | Send `remittance` or `invoice` for a plan with `RequireCreditCard` false (B2); unset otherwise. Valid values depend on the site's invoicing architecture: legacy `invoice`, `automatic`; Relationship Invoicing `remittance`, `automatic`, `prepaid`. | same |
| `PaymentProfileId`, `PaymentProfileAttributes`, `CreditCardAttributes`, `BankAccountAttributes` | Leave out: no card capture in scope. "Payment information may be required to create a subscription, depending on the options for the Product." | `SRC/Api/Subscriptions.cs` remarks |
| `NextBillingAt`, `InitialBillingAt`, `DeferSignup`, `ProductPricePointHandle`/`Id`, `CustomPrice`, `CouponCodes`, `Components`, `Currency`, `AgreementAcceptance` ("Required when creating a subscription with Maxio Payments"), rest | Leave out. Note: `DeferSignup` and `DunningCommunicationDelayEnabled` default to `false` and **are sent on the wire** as `"defer_signup":false,"dunning_communication_delay_enabled":false` (probed): a test asserting the exact body must expect them. | same |

### Response fields read (all nullable)

| Model | Fields `Name (wire): type` | Source |
| --- | --- | --- |
| `MaxioAdvancedBilling.Models.Product` | `Id (id): int?` · `Name (name): string?` · `Handle (handle): string?` · `Description (description): string?` · `PriceInCents (price_in_cents): long?` · `Interval (interval): int?` · `IntervalUnit (interval_unit): IntervalUnit?` · `RequireCreditCard (require_credit_card): bool?` = whether a payment profile is required at signup (**not** `RequestCreditCard`, which is deprecated) · `ArchivedAt (archived_at): DateTimeOffset?` · `TrialInterval`, `TrialIntervalUnit`, `TrialPriceInCents`, `InitialChargeInCents` if shown. **No currency field**: plan currency comes from `ReadSite`. | `SRC/Models/Product.cs` |
| `MaxioAdvancedBilling.Models.Subscription` | `Id (id): int?` · `State (state): SubscriptionState?` · `Reference (reference): string?` · `Product (product): Product?` (null for product-less subscriptions) · `ProductPriceInCents (product_price_in_cents): long?` = the recurring amount this subscription pays; may differ from the product's current price, so prefer it · `Currency (currency): string?` · **next billing date: `NextAssessmentAt (next_assessment_at): DateTimeOffset?`** ("when capture of payment will be tried or retried"), fall back to `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?` ("when the next regularly scheduled attempted charge will occur") · `CancelAtEndOfPeriod (cancel_at_end_of_period): bool?` · `ActivatedAt`, `CreatedAt`, `CanceledAt`, `ExpiresAt`: `DateTimeOffset?` | `SRC/Models/Subscription.cs` |
| `MaxioAdvancedBilling.Models.CustomerErrorResponseModel` | `Errors (errors): MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse?` with `TryGetCustomerError(out CustomerError?)`, `TryGetListOfString(out IReadOnlyList<string>?)`, `TryGetUnknown(out JsonElement)`, and `Match(onCustomerError, onListOfString, otherwise)`. `MaxioAdvancedBilling.Models.CustomerError`: `Customer (customer): string?` + `AdditionalProperties` (enumerable `KeyValuePair<string, JsonElement>`). **`{"errors":{"reference":["taken"]}}` lands in `CustomerError.AdditionalProperties` with `Customer` null (probed): read both.** | the three files named |

### `MaxioAdvancedBilling.Models.Enums.SubscriptionState` (open enum, not a C# enum; raw text on `.Value`)

| Member (wire) | Doc group | For "already subscribed to this plan" |
| --- | --- | --- |
| `Active` (`active`), `Trialing` (`trialing`), `Assessing` (`assessing`), `Pending` (`pending`), `Paused` (`paused`) | Live | blocks: return the existing one |
| `PastDue` (`past_due`), `SoftFailure` (`soft_failure`), `Unpaid` (`unpaid`) | Problem | blocks |
| `OnHold` (`on_hold`), `Suspended` (`suspended`) | End of Life, but the doc says each is expected to, or can, return to active | blocks (YC4) |
| `AwaitingSignup` (`awaiting_signup`) | in the enum, in no doc group; "behaves like any other" subscription | blocks |
| `Canceled` (`canceled`), `Expired` (`expired`), `FailedToCreate` (`failed_to_create`), `TrialEnded` (`trial_ended`) | End of Life | ended: a new subscription is allowed |
| null, or a value the SDK does not declare | none | blocks, so an unknown state never causes a second charge |

Source: `SRC/Models/Enums/SubscriptionState.cs`, `SRC/Models/Subscription.cs`, `CreateSubscription.InitialBillingAt` docs. `IntervalUnit`: `Day` (`day`), `Month` (`month`).

### References

| Fact | Consequence | Source |
| --- | --- | --- |
| Customer `reference`: "you can only create one customer for a given reference value" | Maxio itself refuses a second customer. A 422 on create may mean another caller won: re-read by reference before reporting it. | `SRC/Api/Customers.cs` remarks |
| Subscription `reference`: **no statement on uniqueness, on reuse after the old subscription ended, or on maximum length** | `UNVERIFIED`. Never depend on either answer: give each re-subscribe a fresh, still deterministic reference `{customerReference}-{planHandle}-{n}`, where `n` = 1 + the highest `n` among this customer's subscriptions (**any** state) whose `Reference` has that prefix, read from `ListCustomerSubscriptions` just before the create. Two racing hosts compute the same `n`. | `SRC/Models/CreateSubscription.cs` |
| Reference value | `customerReference` = short fixed prefix + hex of SHA-256 over the trimmed, upper-invariant username. References travel in query strings, so do not put the email there. Never use the identity GUID (it changes on in-memory restarts). | task + T8 |

### Client construction, auth, servers

| Fact | Value | Source |
| --- | --- | --- |
| Registration | `services.AddMaxioAdvancedBillingClient(Action<MaxioAdvancedBillingClientOptions>? configure = null)` returns `IHttpClientBuilder`; callable from this repo's C# language version (probed). The callback receives **no** `IServiceProvider`. HTTP client name: `MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName`. | `SRC/ServiceCollectionExtensions.cs` |
| Credential | `options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }`. `Password` is the documented literal `x`, not a secret. | `sdk-map.md` Servers & auth |
| Environment | `options.Environment = MaxioAdvancedBilling.Servers.ServerEnvironment.Us` in both cases | same |
| **`Maxio:BaseUrl` blank** | `options.Server.Production.Us.Site = <Maxio:Subdomain>`; leave `BaseUrl` at its default `https://{site}.chargify.com`. The SDK's own `Site` default is the literal `"subdomain"`, so a missing value silently targets a wrong host: hence the startup check. | `SRC/Servers/ProductionOptions.cs` |
| **`Maxio:BaseUrl` set** | `options.Server.Production.Us.BaseUrl = <Maxio:BaseUrl>`; `Site` not needed. Used verbatim: `http://` and a path both work (probed: `http://localhost:9999/some/path/` gives `http://localhost:9999/some/path/customers/lookup.json`); one or more trailing `/` are trimmed. A query or fragment would break the URL, so reject it at startup. | `SRC/Core/Models/UrlTemplate.cs`, `SRC/Core/UriFactory.cs` |
| Server group `Ebb` (`options.Server.Ebb.Us`) | **Not in scope**: every operation above resolves through `Production`. Set nothing. | operations pages |
| Handle on the wire | `handle:` is percent-encoded: `/product_families/handle%3A<handle>/products.json` (probed). A stub must decode the path. That Maxio accepts the encoded colon is `UNVERIFIED`: if the smoke run returns 404, resolve the numeric id once via `client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest())` (`GET /product_families.json`; Case B; `ProductFamilyResponse.ProductFamily?` with `Id`, `Handle`), match `Handle`, and pass the id as the string. | `SRC/Core/TemplateParamsFactory.cs`, `map/operations/ProductFamilies.md` |
| Namespaces for catches | `MaxioAdvancedBilling.Core.Exceptions` (whole `SdkException` family) · `MaxioAdvancedBilling.Core.ErrorResponse` (`RawError`) · `MaxioAdvancedBilling.Errors` | `sdk-map.md` |
| Build | Builds from `src/Infrastructure` and `src/PublicApi` with no package downgrade or conflict; a net8.0 app picks the SDK's `netstandard2.0` target and runs on the 8.0.31 runtime (probed). The SDK source needs the .NET 10 SDK to compile. ASP.NET Core 8.0.31 **is** installed on this machine, contrary to `PHASE-BUILD.md`. | probed |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| `planHandle` in `POST api/subscriptions` must be the handle (ordinal match) of a non-archived product in the configured family | `CreateSubscription` ← `ListProductsForProductFamily` | The subscribe method of the Infrastructure billing service, before the claim is taken and before any write: it reads the step 5 list and rejects a handle not in it. `ReadProductByHandle` is not used: it would accept a product of another family. If the list was cut short and the handle is missing, answer "unavailable", not "unknown plan". |

## 3. Trap notes

| # | Step | Hazard |
| --- | --- | --- |
| T1 | 2 | The client is captured for the life of the process: how its transport and options are set decides whether DNS changes are ever seen. **MUST load `maxio-advanced-billing:dotnet-client-initialization`** |
| T2 | 2 | A missing or blank credential does not fail construction, and the SDK has its own fallback source, so a wrong deployment can start and look healthy. **MUST load `maxio-advanced-billing:dotnet-authentication`** |
| T3 | 2 | `Infrastructure.Dependencies.ConfigureServices` is shared with `src/Web`, which has no `Maxio` section: a startup check there stops the storefront. Reading settings eagerly at registration also misses values a test host adds later. **MUST load `maxio-advanced-billing:dotnet-client-initialization`** |
| T4 | 5, 7 | What `Timeout` actually bounds, and how long a caller can really wait once retries and a provider-supplied wait are added. Subscribe makes several calls in one request. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| T5 | 6, 7 | Which failures cause a POST to be sent again by the SDK itself: an assumption here can create a second subscription. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| T6 | 7 | A shopper closing the browser mid-create: which exception that raises, whether an SDK catch sees it, and what it leaves at Maxio. **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| T7 | 5 | A hand-written page loop has no natural end if the server ignores `page`. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| T8 | 2, 6 | Customer bodies carry an email and names, and references travel in URLs: what the SDK's logger writes, and what can switch it on. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| T9 | 5 to 9 | Request records versus body models have near-identical names (`CreateCustomerOperationRequest` / `CreateCustomerRequest` / `CreateCustomer`), and optional arguments follow the record. **MUST load `maxio-advanced-billing:dotnet-calling-endpoints`** |
| T10 | 6, 9 | Union and open-enum members do not behave like C# enums or nullable fields, and unknown values arrive without an exception. **MUST load `maxio-advanced-billing:dotnet-models`** |
| T11 | 5 to 10 | Several SDK failures share no typed base with the per-operation error, and SDK exception messages contain the host and path, while `ExceptionMiddleware` writes `exception.Message` to the caller. **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| T12 | 11 | Reading a captured request body after the call, counting sends, and faking a connection loss each have a wrong way that passes. **MUST load `maxio-advanced-billing:dotnet-testing`** |

Store facts for step 4 (EF Core 8.0.2, probed; not SDK traps):

- A duplicate primary key on `SaveChanges` throws **`System.ArgumentException`** on the InMemory provider, **not** `DbUpdateException`. SQL Server throws `DbUpdateException`. Catch both, then confirm by reading the row back; rethrow if it is not there.
- After a refused insert the entity stays tracked as `Added`, so the next `SaveChanges` on that scoped `CatalogContext` retries it. Use a fresh scope/context per claim write, or detach it.
- An app-assigned `Guid` marked `IsConcurrencyToken()` is enforced by InMemory for updates and deletes (`DbUpdateConcurrencyException`). `ExecuteUpdateAsync` and `BeginTransactionAsync` both **throw** on InMemory: do not use them.

## 4. REQUIRED READING (all before implementation starts)

- `maxio-advanced-billing:dotnet-client-initialization` · step 2
- `maxio-advanced-billing:dotnet-authentication` · step 2
- `maxio-advanced-billing:dotnet-configuration-resilience` · steps 2, 5 to 8
- `maxio-advanced-billing:dotnet-calling-endpoints` · steps 5 to 9
- `maxio-advanced-billing:dotnet-models` · steps 5 to 9
- `maxio-advanced-billing:dotnet-error-handling` · steps 5 to 10
- `maxio-advanced-billing:dotnet-testing` · step 11

Hazard row: a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | **Credential fail-fast** | Bound in code from `IConfiguration` section `Maxio`. Options validation at host start refuses to boot, naming the key and never the value, when: `Maxio:ApiKey` is blank; `Maxio:ProductFamilyHandle` is blank; `Maxio:BaseUrl` is blank **and** `Maxio:Subdomain` is blank; `Maxio:BaseUrl` is set but is not an absolute `http`/`https` URL, or has a query or fragment. The Basic password is a constant, so there is nothing to check. `BasicAuth` is always set in code, so the SDK's own credential variables are never read. Existing `tests/PublicApiIntegrationTests` boot the real `Program`: put dummy, non-secret `Maxio` values in `appsettings.test.json`, with `Maxio:BaseUrl` on an unroutable loopback address. |
| 2 | **Secret sourcing & rotation** | .NET user-secrets of `src/PublicApi` in Development; any `IConfiguration` provider elsewhere (`Maxio:ApiKey`). The registration builds the options object once, when the client is first resolved, and captures it in the singleton: a rotated key needs a restart. Accepted; rotation without restart is not required. |
| 3 | **Total timeout budget** | `options.Timeout` = 10 s; `options.Retry` = `MaxRetries` 2, `Delay` 500 ms. The bound callers get is one deadline token in the billing service, shared by every SDK call of an inbound request: **20 s** for plans and my-subscriptions, **30 s** for subscribe, plus a separate **10 s** token used only to settle an unknown outcome. Worst case for subscribe: 50 s (both creates settling). Constants in code: only the four `Maxio` keys may exist. `ReadSite` is cached for an hour. For the plan list it is best effort (`MaxRetries = 0`, `Timeout` 3 s, currency null on failure); for a create it is required (it decides the collection method) and is read before the write. |
| 4 | **Write-retry ownership** | The SDK may resend **neither** POST: both `CreateCustomer` and `CreateSubscription` pass `RequestOptions { MaxRetries = 0 }`. GETs use the client's retries. Only this application decides to send a write again, and only after a re-read. |
| 5 | **Idempotency & ambiguous writes** | No request record in scope has an idempotency key; the automatic `Idempotency-Key` header is not one. `CreateCustomer`: `reference` is documented unique; reconcile with `ReadCustomerByReference`. `CreateSubscription`: `reference` is not documented unique, so it is only a search key; prevention is the claim plus the `ListCustomerSubscriptions` check; reconcile with `FindSubscription`. |
| 6 | **Observability** | Information: claim taken / waited on / taken over, subscription created or reused. Warning: provider 4xx, unknown outcome recorded, page cap hit. Error: auth or configuration failure, sweep failure. Fields: operation, HTTP status, claim key, references, Maxio ids. The in-scope error bodies carry **no** correlation id: log the app's `BaseRequest.CorrelationId()` where there is one. `appsettings.json` defaults to Warning, so the SDK's per-request lines stay off. |
| 7 | **Sensitive data** | `CreateCustomer` carries an email and names, so `LogRequestBody`, `LogRequestHeaders` and `LogResponseHeaders` stay false. The registration extension fills `LoggerFactory` from the container, which disables `MAXIO_ADVANCED_BILLING_LOG`; a client built by hand in tests sets it explicitly. No form bodies in scope. Never log or return `RawError` bodies, SDK exception messages or request bodies. |
| 8 | **Environment selection** | Only server group `Production`, environment `Us`. Each deployment sets `Maxio:Subdomain`, or `Maxio:BaseUrl` to override. There is no sandbox environment in the SDK: test traffic is separated by site (its subdomain and API key), and automated tests never leave the stub. An EU-hosted site is reached by setting `Maxio:BaseUrl`, not by a fifth key. |
| 9 | **Duplicate prevention under concurrency** | See DUPLICATE CLAIMS. The claim lives in `CatalogContext`. Under `UseOnlyInMemoryDatabase=true` claims die with the process; the `ListCustomerSubscriptions` check before every create covers a restart, and the claim covers concurrency inside one run. |
| 10 | **Partial results** | Plans list only: see PAGED READS. |
| 11 | **Unknown outcomes** | Both creates treat these as unknown, not failed: `SdkConnectionException` (including `SdkTimeoutException`), our own deadline expiring, status 408 or >= 500, a 2xx that cannot be read or has a null payload. The catch re-reads by reference; if still unsettled it stores `Unknown` for the sweep and the caller gets 202 "processing". A 4xx other than 408 is a refusal: release the claim. `AuthSchemeException` means nothing was sent: release the claim. |

Once a claim is held, no call in the flow may observe the HTTP request's abort token, only the deadline token from row 3.

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | New claim table in `CatalogContext`; primary key derived from `customerReference` | Primary-key refusal on the claim insert | `catch` for `ArgumentException` (InMemory) and `DbUpdateException` (SQL Server) around that insert, filtered to exactly the duplicate-key error; the loser then waits for the winner's customer id | claim: `BillingClaimStore.TryInsertAsync` (via `AcquireAsync` in `SubscriptionBillingService.EnsureCustomerAsync`), then call: `MaxioGateway.CreateCustomerAsync` |
| `CreateSubscription` | Same table; primary key derived from `customerReference` + plan handle | Primary-key refusal on the claim insert. Re-using a finished, expired or unknown row is an update guarded by an app-assigned `Guid` concurrency token, so only one taker wins. | Same `catch` for the insert; `DbUpdateConcurrencyException` for the takeover; the loser polls the row, then returns the recorded subscription or 202 | claim: `BillingClaimStore.TryInsertAsync` / `TryUpdateAsync` takeover (via `AcquireAsync` in `SubscriptionBillingService.SubscribeAsync`), then call: `MaxioGateway.CreateSubscriptionAsync` |

Claim row life cycle: `Pending` (with a lease of 2 minutes, longer than the 50 s worst case) → `Completed` (Maxio id stored) or `Unknown`; deleted when the provider refuses. The subscription reference is saved on the row **before** `CreateSubscription` is sent. On a `Completed` row, check Maxio: a blocking state returns that subscription (200); an ended one allows takeover with the next `n`. On an `Unknown` or lease-expired row, re-read by the stored reference first and only then create.

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` | `PerPage` 200, stop on a page shorter than 200, hard cap 50 pages, and the 20 s deadline (which fails the call rather than truncating) | A boolean `truncated` on the service's plan-list result and on the `GET api/subscription-plans` response | `MaxioGateway.ListProductsAsync` sets `SubscriptionPlanList.IsTruncated`; `SubscriptionPlanListEndpoint.HandleAsync` copies it to `Truncated` |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference` | Customer `reference` (hash of the username) | `catch` in `SubscriptionBillingService.CreateCustomerAsync`; left `Unknown` by `EnsureCustomerAsync`, settled by `SettleAbandonedClaimAsync` | `SubscriptionBillingServiceTests.FindsTheRecordWhenTheConnectionDropsAfterACreateTookEffect` |
| `CreateSubscription` | `FindSubscription` (404 = not there yet; `failed_to_create` = refused) | Subscription `reference` stored on the claim | `catch` in `SubscriptionBillingService.SubscribeUnderClaimAsync`; left `Unknown` there, settled by the next request or `SettleAbandonedClaimAsync` | `SubscriptionBillingServiceTests.FindsTheRecordWhenTheConnectionDropsAfterACreateTookEffect`, `ReportsProcessingAndDoesNotSendAgainWhileASubscriptionCreateMayStillLand`, `SweepRecordsASubscriptionThatLandedLate` |

Settling: re-read up to 3 times within the 10 s settle budget. Found: complete the claim and return it as a success. Not found, or the re-read fails: store `Unknown`. The sweep (step 8) runs every 30 s over `Unknown` and lease-expired rows: found completes the row; still not found 2 minutes after the write (`SettleWindow`) releases it; until then a repeated request also answers 202 rather than sending again. A `CreateCustomer` that stays unknown means no subscription was sent: release the subscription claim and answer 503.

## 6. Assumptions & Blockers

**Blockers:** none for the two seeded plans.

**Assumptions**

- **B1. Live smoke run (2026-12-23):** Maxio accepts the encoded `handle%3A` path. Whether it refuses a reused subscription `reference`, and the length limit of `reference`, were not tested; the design does not depend on either unless a very long plan handle is used.
- **B2. Payment collection method: settled live.** With it unset the sandbox answers 422 "No payment method was on file for the $299.00 balance". `MaxioGateway.ChooseCollectionMethodAsync` sends `CollectionMethod.Invoice` when `ReadSite` gives `RelationshipInvoicingEnabled` false, else `CollectionMethod.Remittance`, and leaves it unset when the plan itself requires a payment method.
- **B3. A plan with `RequireCreditCard == true` will probably be refused**, because this app captures no card. It is still listed with that flag; the provider's 422 messages reach the caller as a 4xx. Not a blocker: no seeded plan has it.
- **B4. US hosting.** `MAXIO_ENVIRONMENT` is `US` here and has no matching `Maxio:` key, so the code does not read it.
- **B5. The SDK reference is local to this machine.** The `ProjectReference` points into the plugin directory: CI (`.github/workflows`, .NET 8 SDK) and `src/PublicApi/Dockerfile` cannot build it, and because `src/Web` references Infrastructure it is affected too. Say so in the hand-over; do not copy the SDK into the repository.

**Decisions made at implementation** (against the recommended default)

- **YC1. Customer first/last name.** Both are `required` by the SDK model and the app has only an email. Whether Maxio rejects blanks is `UNVERIFIED`, so never send blanks. Default: first name = the email's local part, last name = a fixed non-empty placeholder. **Decided:** as the default; last name "eShopOnWeb Customer" (`MaxioGateway.CreateCustomerAsync`).
- **YC2. What the losing click gets.** Default: poll the claim for up to 10 s, then 200 with the same subscription, or 202 "processing". **Decided:** as the default (`SubscriptionBillingService.SubscribeAsync`, `_claimPatience`).
- **YC3. Claim entity.** One table with a kind column or two tables; names; column lengths. Default: one table. **Decided:** one table, `BillingClaims` (`BillingClaim`, `BillingClaimConfiguration`).
- **YC4. `on_hold` and `suspended` block a new subscription to the same plan.** Maxio's docs group both as End of Life, yet both can return to active and bill again. Default: block. **Decided:** block (`MaxioGateway._endedStates`).
- **YC5. Status codes.** Default: created 201; existing live subscription 200; unknown outcome 202; unknown `planHandle` 400; provider 422 → 422 with its messages; other provider 4xx on a write → 422 with a generic message; provider 401/403, `AuthSchemeException`, or product family 404 → 502; provider 429 or 5xx, connection failure → 503; timeout or deadline on a read → 504. All messages caller-safe. **Decided:** as the default (`ExceptionMiddleware.HandleExceptionAsync`, `CreateSubscriptionEndpoint.HandleAsync`, `MaxioGateway.FromStatus`).
- **YC6. Plan currency.** `Product` has none. Default: the best-effort `ReadSite` call; null when unavailable. **Decided:** as the default (`MaxioGateway.ReadCurrencyAsync`).
