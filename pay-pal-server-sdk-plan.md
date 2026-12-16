# PayPal Server SDK integration plan — eShopOnWeb payments + saved cards

SDK root (plugin-relative): `sdk/dotnet/` (on this machine: `C:\claude-runs\t3hasaan-task3-plugin-cli260-oc-openrouterdeepseekdeepseekv41flash1214high-008\marketplace\plugins\paypal-server-sdk\sdk\dotnet\`).

## 1. Scope & sequence

1. Bind `PayPal` settings (`ClientId`, `ClientSecret`, `Environment`, `Currency`, `BaseUrl`), validate on start, register the SDK client with `AddPayPalServerSdkClient` + base-URL override (`PayPalServerSdkClientOptions`).
2. Add payment/saved-card persistence to `CatalogContext` and the existing `Order`/`OrderItem` aggregate (`Order` gains payment state; `PaymentMethod` gains owner/token/descriptor fields; add `RefundRecord`, `PaymentClaim`).
3. Implement `IPaymentService` in Infrastructure using the SDK:
   - Place order: catalog lookup + `Order` creation (`POST /api/orders`).
   - Save/list/delete card: `Vault.CreatePaymentToken`, local ownership store, `Vault.DeletePaymentToken`.
   - Pay/authorize: `Orders.CreateOrder` (intent `AUTHORIZE`) then `Orders.AuthorizeOrder` with `payment_source.card` (one-off) or `payment_source.card.vault_id` (saved card). `Orders.GetOrder` settles unknown outcomes.
   - Fulfil/capture: `Payments.GetAuthorizedPayment`, `Payments.ReauthorizePayment` when stale, `Payments.CaptureAuthorizedPayment`; store capture amount/fee/net from `CapturedPayment.SellerReceivableBreakdown`.
   - Cancel/void: `Payments.VoidPayment`.
   - Refund: `Payments.RefundCapturedPayment` with caller idempotency key + remaining-refundable validation.
   - Reconciliation: `TransactionSearch.SearchTransactions` (all pages, chunked to ≤31 days).
4. Expose endpoints on `src/PublicApi` following existing MinimalApi.Endpoint conventions, JWT auth, admin role for fulfil/cancel/reconciliation.
5. Build, run, and self-verify against PayPal sandbox with direct card + saved-card reuse.

## 2. CONTRACT SHEET

> Signatures are generated code, verbatim: each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
> Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

### Client construction / auth / server facts

- Client: `new PayPalServerSdkClient(HttpClient httpClient, PayPalServerSdkClientOptions options)`; DI: `services.AddPayPalServerSdkClient(Action<PayPalServerSdkClientOptions>? configure)` returns `IHttpClientBuilder`; singleton.
- `PayPalServerSdkClientOptions`: `Environment: ServerEnvironment` (default `Sandbox`), `Retry: RetryOptions`, `Logging: LoggingOptions`, `TimeProvider`, `Server: ServerOptions`, `Timeout: TimeSpan` (100s default, per attempt), `StreamReadTimeout`, `Hooks`, `Oauth2: OAuth2ClientCredentials?`.
- Auth: `options.Oauth2 = new PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials.OAuth2ClientCredentials { ClientId, ClientSecret }`.
- Environment: `ServerEnvironment.Sandbox` only (`PayPalServerSdk.Servers`). Base URL override: `options.Server.Default.Sandbox.BaseUrl` (also used for `/v1/oauth2/token` via `AuthSchemes`).
- Source: `sdk/dotnet/sdk-map.md`, `src/PayPalServerSdk/PayPalServerSdkClientOptions.cs`, `ServerOptions.cs`, `Servers/DefaultOptions.cs`, `AuthSchemes.cs`, `ServiceCollectionExtensions.cs`, `Core/Authentication/OAuth2/ClientCredentials/OAuth2ClientCredentials.cs`.

| Operation | Signature | Request record + members | Body model + fields | Response envelope + inner fields read | Error case/accessors | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `client.Orders.CreateOrder` | `Task<Order> CreateOrder(CreateOrderRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `CreateOrderRequest`: `Body: OrderRequest required`, `PayPalRequestId: string?`, `Prefer: string = "return=minimal"`, `PayPalMockResponse`, `PayPalPartnerAttributionId`, `PayPalClientMetadataId`, `PayPalAuthAssertion` | `OrderRequest`: `Intent: CheckoutPaymentIntent required` (use `CheckoutPaymentIntent.Authorize`), `PurchaseUnits: IReadOnlyList<PurchaseUnitRequest> required`, `PaymentSource: PaymentSource?`, `Payer?`, `ApplicationContext?`. `PurchaseUnitRequest`: `Amount: AmountWithBreakdown required` (`CurrencyCode: string required`, `Value: string required`, `Breakdown?`), `ReferenceId?`, `CustomId?`, `InvoiceId?`, `Description?` | `Order`: `Id`, `Status: OrderStatus?`, `PurchaseUnits?` | Case A `ApiException<CreateOrderError>`: `TryGetError(out Error? value)` [400,401,422], `TryGetRawError(out RawError?)` | none | `map/operations/Orders.md`, `Requests/Orders/CreateOrderRequest.cs`, `Models/OrderRequest.cs`, `Models/PurchaseUnitRequest.cs`, `Models/AmountWithBreakdown.cs`, `Models/Order.cs`, `Models/Enums/CheckoutPaymentIntent.cs` |
| `client.Orders.AuthorizeOrder` | `Task<OrderAuthorizeResponse> AuthorizeOrder(AuthorizeOrderRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `AuthorizeOrderRequest`: `Id: string required` (regex `^[A-Z0-9]+$`), `Body: OrderAuthorizeRequest?`, `PayPalRequestId: string?`, `Prefer`, `PayPalMockResponse`, `PayPalClientMetadataId`, `PayPalAuthAssertion` | `OrderAuthorizeRequest`: `PaymentSource: OrderAuthorizeRequestPaymentSource?`. `OrderAuthorizeRequestPaymentSource`: `Card: CardRequest?`, `Token: Token?`, ... `CardRequest`: `Name?`, `Number?`, `Expiry?` (`YYYY-MM`), `SecurityCode?`, `BillingAddress: Address?` (`CountryCode: string required`), `VaultId?`, `SingleUseToken?`, `Attributes?`, `StoredCredential?`, `NetworkToken?`, `ExperienceContext?` | `OrderAuthorizeResponse`: `Id`, `Status: OrderStatus?`, `PurchaseUnits: IReadOnlyList<PurchaseUnit>?`; read `PurchaseUnits[0].Payments.Authorizations[0]` (`AuthorizationWithAdditionalData`: `Id`, `Status: AuthorizationStatus?`, `ExpirationTime`, `Amount`) | Case A `ApiException<AuthorizeOrderError>`: `TryGetError(out Error? value)` [400,401,403,404,422,500], `TryGetRawError(out RawError?)` | none | `map/operations/Orders.md`, `Requests/Orders/AuthorizeOrderRequest.cs`, `Models/OrderAuthorizeRequest.cs`, `Models/OrderAuthorizeRequestPaymentSource.cs`, `Models/CardRequest.cs`, `Models/Address.cs`, `Models/OrderAuthorizeResponse.cs`, `Models/PurchaseUnit.cs`, `Models/PaymentCollection.cs`, `Models/AuthorizationWithAdditionalData.cs` |
| `client.Orders.GetOrder` | `Task<Order> GetOrder(GetOrderRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `GetOrderRequest`: `Id: string required`, `Fields: string?`, `PayPalMockResponse?`, `PayPalAuthAssertion?` | none (GET) | `Order`: `Id`, `Status`, `PurchaseUnits[].Payments.Authorizations[]` / `.Captures[]` | Case A `ApiException<GetOrderError>`: `TryGetError(out Error?)` [401,404], `TryGetRawError` | none | `map/operations/Orders.md`, `Requests/Orders/GetOrderRequest.cs`, `Models/Order.cs` |
| `client.Payments.GetAuthorizedPayment` | `Task<PaymentAuthorization> GetAuthorizedPayment(GetAuthorizedPaymentRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `GetAuthorizedPaymentRequest`: `AuthorizationId: string required`, `PayPalMockResponse?`, `PayPalAuthAssertion?` | none | `PaymentAuthorization`: `Id`, `Status: AuthorizationStatus?`, `ExpirationTime`, `Amount` | Case A `ApiException<GetAuthorizedPaymentError>`: `TryGetError(out Error?)` [401,403,404], `TryGetNoContent(out RawError?)` [500], `TryGetRawError` | none | `map/operations/Payments.md`, `Requests/Payments/GetAuthorizedPaymentRequest.cs`, `Models/PaymentAuthorization.cs`, `Models/Enums/AuthorizationStatus.cs` |
| `client.Payments.ReauthorizePayment` | `Task<PaymentAuthorization> ReauthorizePayment(ReauthorizePaymentRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `ReauthorizePaymentRequest`: `AuthorizationId: string required`, `Body: ReauthorizeRequest?`, `PayPalRequestId?`, `Prefer`, `PayPalAuthAssertion?` | `ReauthorizeRequest`: `Amount: Money?` (`CurrencyCode: string required`, `Value: string required`) | `PaymentAuthorization` (`Id`, `Status`, `ExpirationTime`, `Amount`) | Case A `ApiException<ReauthorizePaymentError>`: `TryGetError(out Error?)` [400,401,403,404,422], `TryGetNoContent(out RawError?)` [500], `TryGetRawError` | none | `map/operations/Payments.md`, `Requests/Payments/ReauthorizePaymentRequest.cs`, `Models/ReauthorizeRequest.cs`, `Models/Money.cs`, `Models/PaymentAuthorization.cs` |
| `client.Payments.CaptureAuthorizedPayment` | `Task<CapturedPayment> CaptureAuthorizedPayment(CaptureAuthorizedPaymentRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `CaptureAuthorizedPaymentRequest`: `AuthorizationId: string required`, `Body: CaptureRequest?`, `PayPalRequestId?`, `Prefer`, `PayPalMockResponse?`, `PayPalAuthAssertion?` | `CaptureRequest`: `Amount: Money?`, `InvoiceId?`, `FinalCapture: bool? = false`, `NoteToPayer?`, `SoftDescriptor?`, `PaymentInstruction?` | `CapturedPayment`: `Id`, `Status: CaptureStatus?`, `Amount: Money?`, `SellerReceivableBreakdown` (`GrossAmount: Money required`, `PaypalFee: Money?`, `NetAmount: Money?`) | Case A `ApiException<CaptureAuthorizedPaymentError>`: `TryGetError(out Error?)` [400,401,403,404,409,422], `TryGetNoContent(out RawError?)` [500], `TryGetRawError` | none | `map/operations/Payments.md`, `Requests/Payments/CaptureAuthorizedPaymentRequest.cs`, `Models/CaptureRequest.cs`, `Models/CapturedPayment.cs`, `Models/SellerReceivableBreakdown.cs` |
| `client.Payments.VoidPayment` | `Task<PaymentAuthorization> VoidPayment(VoidPaymentRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `VoidPaymentRequest`: `AuthorizationId: string required`, `PayPalRequestId?`, `Prefer`, `PayPalMockResponse?`, `PayPalAuthAssertion?` | none (empty body) | `PaymentAuthorization`: `Id`, `Status` | Case A `ApiException<VoidPaymentError>`: `TryGetError(out Error?)` [401,403,404,409,422], `TryGetNoContent(out RawError?)` [500], `TryGetRawError` | none | `map/operations/Payments.md`, `Requests/Payments/VoidPaymentRequest.cs`, `Models/PaymentAuthorization.cs` |
| `client.Payments.RefundCapturedPayment` | `Task<Refund> RefundCapturedPayment(RefundCapturedPaymentRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `RefundCapturedPaymentRequest`: `CaptureId: string required`, `Body: RefundRequest?`, `PayPalRequestId?`, `Prefer`, `PayPalMockResponse?`, `PayPalAuthAssertion?` | `RefundRequest`: `Amount: Money?`, `CustomId?`, `InvoiceId?`, `NoteToPayer?`, `PaymentInstruction?` | `Refund`: `Id`, `Status: RefundStatus?`, `Amount: Money?`, `SellerPayableBreakdown.TotalRefundedAmount` | Case A `ApiException<RefundCapturedPaymentError>`: `TryGetError(out Error?)` [400,401,403,404,409,422], `TryGetNoContent(out RawError?)` [500], `TryGetRawError` | none | `map/operations/Payments.md`, `Requests/Payments/RefundCapturedPaymentRequest.cs`, `Models/RefundRequest.cs`, `Models/Refund.cs`, `Models/SellerPayableBreakdown.cs` |
| `client.Vault.CreatePaymentToken` | `Task<PaymentTokenResponse> CreatePaymentToken(CreatePaymentTokenRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `CreatePaymentTokenRequest`: `Body: PaymentTokenRequest required`, `PayPalRequestId?` | `PaymentTokenRequest`: `PaymentSource: PaymentTokenRequestPaymentSource required`, `Customer: Customer?` (`MerchantCustomerId?`, `Id?`). `PaymentTokenRequestPaymentSource`: `Card: PaymentTokenRequestCard?`. `PaymentTokenRequestCard`: `Name?`, `Number?`, `Expiry?`, `SecurityCode?`, `Brand?`, `BillingAddress?` | `PaymentTokenResponse`: `Id`, `PaymentSource: PaymentTokenResponsePaymentSource?` -> `Card: CardPaymentTokenEntity?` (`LastDigits`, `Brand`, `Expiry`, `Name`) | Case A `ApiException<CreatePaymentTokenError>`: `TryGetErrorPaymentMethodTokens(out ErrorPaymentMethodTokens?)` [400,403,404,422,500], `TryGetRawError` | none | `map/operations/Vault.md`, `Requests/Vault/CreatePaymentTokenRequest.cs`, `Models/PaymentTokenRequest.cs`, `Models/PaymentTokenRequestPaymentSource.cs`, `Models/PaymentTokenRequestCard.cs`, `Models/PaymentTokenResponse.cs`, `Models/PaymentTokenResponsePaymentSource.cs`, `Models/CardPaymentTokenEntity.cs` |
| `client.Vault.DeletePaymentToken` | `Task DeletePaymentToken(DeletePaymentTokenRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `DeletePaymentTokenRequest`: `Id: string required` (regex `^[0-9a-zA-Z_-]+$`, len ≤36) | none (DELETE) | `void` (`VoidResponse` in AsResult) | Case A `ApiException<DeletePaymentTokenError>`: `TryGetErrorPaymentMethodTokens(out ErrorPaymentMethodTokens?)` [400,403,500], `TryGetRawError` | none | `map/operations/Vault.md`, `Requests/Vault/DeletePaymentTokenRequest.cs`, `Models/ErrorPaymentMethodTokens.cs` |
| `client.TransactionSearch.SearchTransactions` | `Task<SearchResponse> SearchTransactions(SearchTransactionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `SearchTransactionsRequest`: `StartDate: string required`, `EndDate: string required`, `TransactionId?`, `TransactionType?`, `TransactionStatus?`, `TransactionAmount?`, `TransactionCurrency?`, `PaymentInstrumentType?`, `StoreId?`, `TerminalId?`, `Fields: string = "transaction_info"`, `BalanceAffectingRecordsOnly: string = "Y"`, `PageSize: int = 100` (1..500), `Page: int = 1` | none (GET) | `SearchResponse`: `TransactionDetails: IReadOnlyList<TransactionDetails>?` -> `TransactionInfo` (`TransactionId`, `InvoiceId`, `CustomField`, `TransactionEventCode`, `TransactionStatus`, `TransactionAmount: MoneyTransactionSearch?`, `FeeAmount?`, `TransactionInitiationDate`, `TransactionUpdatedDate`), `TotalItems`, `TotalPages`, `Page` | Case B `ApiException<RawError>` (`StatusCode`, `ReadAsString()`, `ReadAsJson<T>()`) | Manual `Page`/`PageSize` loop; stop at `TotalPages` or empty/short page; hard page cap + `truncated` flag; chunk ranges to ≤31 days | `map/operations/TransactionSearch.md`, `Requests/TransactionSearch/SearchTransactionsRequest.cs`, `Models/SearchResponse.cs`, `Models/TransactionDetails.cs`, `Models/TransactionInformation.cs`, `Models/MoneyTransactionSearch.cs` |

### Enum value tables needed

| Enum | Values used | Source |
| --- | --- | --- |
| `CheckoutPaymentIntent` | `CheckoutPaymentIntent.Authorize` (`"AUTHORIZE"`) | `Models/Enums/CheckoutPaymentIntent.cs` |
| `OrderStatus` | `Created`, `Saved`, `Approved`, `Voided`, `Completed`, `PayerActionRequired` | `Models/Enums/OrderStatus.cs` |
| `AuthorizationStatus` | `Created`, `Captured`, `Denied`, `PartiallyCaptured`, `Voided`, `Pending` | `Models/Enums/AuthorizationStatus.cs` |
| `CaptureStatus` | `Completed`, `Declined`, `PartiallyRefunded`, `Pending`, `Refunded`, `Failed` | `Models/Enums/CaptureStatus.cs` |
| `RefundStatus` | `Cancelled`, `Failed`, `Pending`, `Completed` | `Models/Enums/RefundStatus.cs` |
| `CardBrand` | `Visa` etc. (string enum, read `.ToString()`) | `Models/Enums/CardBrand.cs` |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| A `payment_source.card.vault_id` sent to `AuthorizeOrder` must be a vaulted token ID returned by `CreatePaymentToken` and owned by the caller | `AuthorizeOrder` ← `CreatePaymentToken` | `PaymentService.PayOrderAsync` loads `PaymentMethod` by `id + OwnerId == caller`, rejects deleted/foreign ids, and passes only its stored `PayPalTokenId` as `CardRequest.VaultId` |
| A `RefundCapturedPayment` amount must not exceed the capture's captured amount less prior refunds | `RefundCapturedPayment` ← `CaptureAuthorizedPayment` | `PaymentService.RefundOrderAsync` validates against stored `Order.CapturedAmount`/`RefundedAmount` under an order lock before calling the SDK |
| A `CaptureAuthorizedPayment`/`VoidPayment`/`ReauthorizePayment` authorization ID must be the current authorization ID returned by `AuthorizeOrder`/`ReauthorizePayment` | `CaptureAuthorizedPayment`/`VoidPayment`/`ReauthorizePayment` ← `AuthorizeOrder` / `ReauthorizePayment` | `Order.AuthorizationId` is updated from `OrderAuthorizeResponse` and from `ReauthorizePayment` response before capture; stale reauthorization uses the returned new id |

## 3. Trap notes

- Client DI callback runs once on first resolve (singleton), so bind credentials/options there once; secret rotation requires process restart — MUST load `dotnet-client-initialization`.
- Credentials must fail fast at startup with the missing key named, never echoing values — MUST load `dotnet-authentication`.
- Every call takes one request record; `requestOptions` precedes `cancellationToken`; use `cancellationToken:` named — MUST load `dotnet-calling-endpoints`.
- Enums are open string classes, not C# enums; models are immutable records; `Money.Value`/`AmountWithBreakdown.Value` are strings — MUST load `dotnet-models`.
- Catch `ApiException<TError>` for the operation's own Case A/B, plus `ResponseDeserializationException`, `SdkTimeoutException`, `SdkConnectionException`, `AuthSchemeException`; do not leak SDK messages — MUST load `dotnet-error-handling`.
- `Timeout` is per attempt, not per call; writes retried on 408/425/429/503 and OAuth 401 re-sent; unknown outcomes need settlement; base URL override must be set on `options.Server.Default.Sandbox.BaseUrl` before construction; `LogRequestBody` stays off for card data — MUST load `dotnet-configuration-resilience`.
- Stub the SDK via its `HttpClient` seam when testing — MUST load `dotnet-testing`.

## 4. REQUIRED READING

- `dotnet-integrate-pay-pal-server-sdk` · workflow and plan/contract grounding
- `dotnet-getting-started` · map, SDK source, auth, idempotency, sensitive data
- `dotnet-client-initialization` · client/DI lifetime and base URL
- `dotnet-authentication` · OAuth2 credentials + fail-fast
- `dotnet-calling-endpoints` · request records, calling, response envelopes
- `dotnet-models` · records, enums, Money strings
- `dotnet-error-handling` · Case A/B, `ResponseDeserializationException`, transport errors
- `dotnet-configuration-resilience` · timeouts, retries, unknown outcomes, pagination, logging, base URL
- `dotnet-testing` · HttpClient stub seam

Hazard: a body that does not match its declared type — a drifted or malformed 2xx response (a missing `required` member) or a non-2xx body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Bind `PayPalOptions` from `PayPal` section (`ClientId`, `ClientSecret`, `Environment`, `Currency`, `BaseUrl`), map `PAYPAL_*` env vars into those keys if unset, `AddOptions<PayPalOptions>().Bind(...).Validate(...).ValidateOnStart()` refusing boot on blank ClientId/ClientSecret/Currency/Environment and naming the missing key (never its value). |
| 2 | Secret sourcing & rotation | Read from `IConfiguration` (user-secrets in Development, env vars mapped); `AddPayPalServerSdkClient` configure callback reads them once when the singleton client is first resolved; rotation takes effect on process restart. |
| 3 | Total timeout budget | `options.Timeout = 30s` per attempt; `PaymentService` wraps each PayPal operation in a linked `CancellationTokenSource` with a 60s total budget (`Bounded(...)`), passing the token to the SDK. |
| 4 | Write-retry ownership | Keep SDK default retries (idempotent GET/DELETE + POST on 408/425/429/503; OAuth 401 resend). All writes supply deterministic `PayPalRequestId` so provider-side dedup protects retries; no `IdempotencyMethods` expansion. |
| 5 | Idempotency & ambiguous writes | `CreateOrder`/`AuthorizeOrder`/`CaptureAuthorizedPayment`/`VoidPayment`/`RefundCapturedPayment` use real `PayPalRequestId` record members plus local `PaymentClaim`/`RefundRecord` primary-key claims. Caller refund idempotency key stored in `RefundRecord` primary key `{orderId}:{key}`; PayPal request id derived deterministically from it. |
| 6 | Observability | Log order/operation IDs and PayPal debug IDs at Information/Warning; never log request bodies or card data. Provider `Error.DebugId` is carried into our error messages/logs. |
| 7 | Sensitive data | Card number/CVV only flow through request DTOs to the SDK and are never persisted or logged. `LoggingOptions.LogRequestBody = false`, headers off; `LoggerFactory` supplied by `AddPayPalServerSdkClient` (disables `PAY_PAL_SERVER_SDK_LOG` env override). |
| 8 | Environment selection | `options.Environment = ServerEnvironment.Sandbox`; `PayPal:BaseUrl`, when set, assigned verbatim to `options.Server.Default.Sandbox.BaseUrl` (applies to every operation and the OAuth token request). |
| 9 | Duplicate prevention under concurrency | `PaymentClaim` rows keyed by deterministic operation key (`pay:{orderId}`, `fulfil:{orderId}`, `cancel:{orderId}`) and `RefundRecord` keyed by `{orderId}:{idempotencyKey}`, written before the SDK call; duplicate primary key rejection caught and existing result returned / 409 in-progress. Per-order `SemaphoreSlim` serializes remaining-refundable calculation. |
| 10 | Partial results | Reconciliation returns `truncated: bool`, `pagesFetched`, `totalPages`; hitting the page cap sets `truncated=true` rather than silently truncating. |
| 11 | Unknown outcomes | On `SdkConnectionException`/`SdkTimeoutException`: authorize/capture settle by `Orders.GetOrder`/`Payments.GetAuthorizedPayment`; create/refund/void re-send once with same `PayPalRequestId`; if still unsettled keep claim status `Unknown` and a same-key retry re-attempts the same provider request. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| Authorize order (`pay`) | `PaymentClaim` table, key `pay:{orderId}` | Primary-key insert failure on `CatalogContext.SaveChangesAsync` | `TryAcquireClaimAsync` catch reloads existing claim; `PayOrderAsync` duplicate branch returns current authorized state or 409 | `PaymentService.PayOrderAsync` → `TryAcquireClaimAsync` before `Orders.CreateOrder`/`Orders.AuthorizeOrder` |
| Capture (`fulfil`) | `PaymentClaim` table, key `fulfil:{orderId}` | Primary-key insert failure on save | `TryAcquireClaimAsync` catch; `FulfilOrderAsync` duplicate branch returns existing fulfilled state or 409 | `PaymentService.FulfilOrderAsync` → `TryAcquireClaimAsync` before `Payments.CaptureAuthorizedPayment` |
| Void (`cancel`) | `PaymentClaim` table, key `cancel:{orderId}` | Primary-key insert failure on save | `TryAcquireClaimAsync` catch; `CancelOrderAsync` duplicate branch returns existing cancelled state or 409 | `PaymentService.CancelOrderAsync` → `TryAcquireClaimAsync` before `Payments.VoidPayment` |
| Refund | `RefundRecord` table, primary key `{orderId}:{idempotencyKey}` | Primary-key insert failure on save | `SaveChangesAsync` catch detaches record, reloads existing by `ClaimKey`, `HandleExistingRefundAsync` returns same `refundId` or 409 in-progress | `PaymentService.RefundOrderAsync` → `RefundRecord` insert before `ExecuteRefundAsync`/`Payments.RefundCapturedPayment` |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `TransactionSearch.SearchTransactions` | `MaxPages = 200` (plus 30-day chunking) | `ReconciliationReport.Truncated = true` (+ `PagesFetched`, `TotalPages`) returned in response body | `PaymentService.FetchPayPalTransactionsAsync` sets truncated/pages; `ReconcileAsync` maps into `ReconciliationReport` |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| CreateOrder / AuthorizeOrder | `Orders.GetOrder` (by `PayPalOrderId`) / re-send with same `PayPalRequestId` | `PayPalOrderId` / `PayPalRequestId` | `PaymentService.PayOrderAsync` catches SdkTimeout/SdkConnection: `SettleCreateOrderAsync` re-sends create with same `PayPalRequestId`; `TryFindAuthorizationInOrderAsync` reads `Orders.GetOrder`; marks claim `Unknown` | Manual sandbox verification only (no injected transport-failure test) |
| CaptureAuthorizedPayment | `Orders.GetOrder` (capture id in purchase unit payments) | `PayPalOrderId` | `PaymentService.FulfilOrderAsync` catch calls `TrySettleCaptureAsync` (`Orders.GetOrder`) and marks claim `Unknown` if not found | Manual sandbox verification only (no injected transport-failure test) |
| VoidPayment | `Payments.GetAuthorizedPayment` | `AuthorizationId` | `PaymentService.CancelOrderAsync` catch calls `TryGetAuthorizationAsync` (`Payments.GetAuthorizedPayment`) and marks claim `Unknown` if not settled | Manual sandbox verification only (no injected transport-failure test) |
| RefundCapturedPayment | re-send with same `PayPalRequestId` (provider stores 45 days) | capture id + caller idempotency key → deterministic `PayPalRequestId` | `PaymentService.ExecuteRefundAsync` catch calls `RetryRefundWithSameKeyAsync` with same request; marks `RefundRecord.Status = Unknown` if still unresolved | Manual sandbox verification only (no injected transport-failure test) |

## 6. Assumptions & Blockers

- Assumption: `POST /api/orders` request body uses `items: [{ catalogItemId, quantity }]`; handler also accepts common aliases (`orderItems`, `productId`, `units`) and optional shipping address with a default.
- Assumption: card details accepted as nested `card: { number, expiry, securityCode|cvv, name, billingAddress }` and flat aliases; expiry normalized from `YYYY-MM`, `MM/YY`, `MM/YYYY`.
- Assumption: refunds endpoint accepts the idempotency key in body `idempotencyKey` or `Idempotency-Key` header; refund endpoint is accessible to the order owner or an administrator (shopper isolation preserved; admin operator can refund any order).
- Assumption: `PayPal:BaseUrl` override is assigned to `Server.Default.Sandbox.BaseUrl`, which the SDK uses for all operations and `/v1/oauth2/token`.
- Assumption: `PayPal:Environment` is `sandbox` (case-insensitive); the SDK exposes only `ServerEnvironment.Sandbox`, so non-sandbox values fail fast with a clear message.
- No blockers identified from the SDK map for the required capabilities.

## 7. Source labels

- All contract rows: `sdk/dotnet/map/operations/*.md`, `sdk/dotnet/sdk-map.md`, and named source files under `sdk/dotnet/src/PayPalServerSdk/`.
- Application design decisions settled in code: persistence via `CatalogContext`/`Order`/`PaymentMethod`/`PaymentClaim`/`RefundRecord`; claims via primary-key `PaymentClaim`/`RefundRecord`; error mapping via `PaymentOperationException` + `ExceptionMiddleware`; response DTOs in `ApplicationCore/Payments/PaymentModels.cs`; endpoint surface in `src/PublicApi/*Endpoints`; base URL override via `options.Server.Default.Sandbox.BaseUrl`; refunds accessible to order owner or administrator.
