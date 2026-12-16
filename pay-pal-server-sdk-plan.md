# PayPal Server SDK integration plan

SDK source root (plugin-relative): `sdk/dotnet/` in the installed `paypal-server-sdk` plugin.

## 1. Scope & sequence

1. Bind `PayPal:` settings (`ClientId`, `ClientSecret`, `Environment`, `Currency`, optional `BaseUrl`) from configuration/environment, validate at startup, register one long-lived `PayPalServerSdkClient`.
2. Persist orders, payment state, refunds, saved cards, and operation claims in `CatalogContext` (existing `Order`/`OrderItem` reused).
3. Flow 1: `CreateOrder` single-step with `Intent = AUTHORIZE` and `PaymentSource.Card` (direct card or saved `vault_id`) for `POST /api/orders/{orderId}/pay`; extract authorization id/status/expiry from response.
4. Flow 1 fulfilment: `GetAuthorizedPayment` / `ReauthorizePayment` when stale, then `CaptureAuthorizedPayment` for `POST /api/orders/{orderId}/fulfil`; persist capture amount, fee, net.
5. Flow 1 cancel: `VoidPayment` for `POST /api/orders/{orderId}/cancel`.
6. Flow 1 refunds: `RefundCapturedPayment` for `POST /api/orders/{orderId}/refunds`, with caller idempotency key and captured-minus-refunded guard.
7. Flow 2: `CreatePaymentToken`, `ListCustomerPaymentTokens`/local ownership, `DeletePaymentToken` for `/api/payment-methods`; pay using saved `vault_id`.
8. Reconciliation: `SearchTransactions` with chunked <=31-day ranges and full page traversal; match to eShop orders by invoice id / custom id / PayPal ids.
9. Error boundary maps SDK failures to coherent HTTP statuses; no card data logged or stored.
10. Build, tests, live sandbox verification with direct card, saved card reuse, capture, cancel, refund, reconciliation.

## 2. CONTRACT SHEET

> Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
> Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

| Controller property · operation | Signature | Request record + members | Body model + fields | Response envelope + fields read | Error case + accessors | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `Orders.CreateOrder` | `CreateOrder(CreateOrderRequest, RequestOptions? = null, CancellationToken = default)` | `CreateOrderRequest`: `Body: OrderRequest required`, `PayPalRequestId: string?`, `Prefer: string = "return=minimal"` | `OrderRequest`: `Intent: CheckoutPaymentIntent required`, `PurchaseUnits: IReadOnlyList<PurchaseUnitRequest> required`, `PaymentSource: PaymentSource?`; `PurchaseUnitRequest`: `Amount: AmountWithBreakdown required`, `InvoiceId`, `CustomId`, `Description`; `AmountWithBreakdown`: `CurrencyCode`, `Value` required | `Order`: `Id`, `Status`, `PurchaseUnits[].Payments.Authorizations[].Id/Status`, `Links` | Case A `ApiException<CreateOrderError>`: `TryGetError(out Error?)` [400,401,422], `TryGetRawError` | none | `map/operations/Orders.md`, `Models/OrderRequest.cs`, `Models/PurchaseUnitRequest.cs`, `Models/AmountWithBreakdown.cs`, `Models/Order.cs` |
| `Orders.AuthorizeOrder` | `AuthorizeOrder(AuthorizeOrderRequest, RequestOptions? = null, CancellationToken = default)` | `AuthorizeOrderRequest`: `Id: string required`, `Body: OrderAuthorizeRequest?`, `PayPalRequestId: string?`, `Prefer` | `OrderAuthorizeRequest`: `PaymentSource: OrderAuthorizeRequestPaymentSource?`; `OrderAuthorizeRequestPaymentSource`: `Card: CardRequest?`, `Token: Token?`; `CardRequest`: `Name`, `Number`, `Expiry` (`YYYY-MM`), `SecurityCode`, `BillingAddress: Address?`, `VaultId`, `StoredCredential`; `Address.CountryCode required` | `OrderAuthorizeResponse`: `Id`, `Status`, `PurchaseUnits[].Payments.Authorizations[].Id/Status/ExpirationTime` | Case A `AuthorizeOrderError`: `TryGetError(out Error?)` [400,401,403,404,422,500], `TryGetRawError` | none | `map/operations/Orders.md`, `Requests/Orders/AuthorizeOrderRequest.cs`, `Models/OrderAuthorizeRequest.cs`, `Models/CardRequest.cs`, `Models/OrderAuthorizeResponse.cs` |
| `Orders.GetOrder` | `GetOrder(GetOrderRequest, RequestOptions? = null, CancellationToken = default)` | `GetOrderRequest`: `Id: string required`, `Fields: string?` | none | `Order`: `Id`, `Status`, `PurchaseUnits[].Payments.Authorizations[]/Captures[]/Refunds[]` | Case A `GetOrderError`: `TryGetError(out Error?)` [401,404], `TryGetRawError` | none | `map/operations/Orders.md`, `Requests/Orders/GetOrderRequest.cs` |
| `Payments.GetAuthorizedPayment` | `GetAuthorizedPayment(GetAuthorizedPaymentRequest, RequestOptions? = null, CancellationToken = default)` | `GetAuthorizedPaymentRequest`: `AuthorizationId: string required` | none | `PaymentAuthorization`: `Id`, `Status`, `ExpirationTime`, `Amount` | Case A `GetAuthorizedPaymentError`: `TryGetError(out Error?)` [401,403,404], `TryGetNoContent(out RawError?)` [500], `TryGetRawError` | none | `map/operations/Payments.md`, `Requests/Payments/GetAuthorizedPaymentRequest.cs`, `Models/PaymentAuthorization.cs` |
| `Payments.ReauthorizePayment` | `ReauthorizePayment(ReauthorizePaymentRequest, RequestOptions? = null, CancellationToken = default)` | `ReauthorizePaymentRequest`: `AuthorizationId: string required`, `Body: ReauthorizeRequest?`, `PayPalRequestId: string?` | `ReauthorizeRequest`: `Amount: Money?`; `Money`: `CurrencyCode`, `Value` required | `PaymentAuthorization`: `Id`, `Status`, `ExpirationTime` | Case A `ReauthorizePaymentError`: `TryGetError(out Error?)` [400,401,403,404,422], `TryGetNoContent(out RawError?)` [500], `TryGetRawError` | none | `map/operations/Payments.md`, `Requests/Payments/ReauthorizePaymentRequest.cs`, `Models/ReauthorizeRequest.cs` |
| `Payments.CaptureAuthorizedPayment` | `CaptureAuthorizedPayment(CaptureAuthorizedPaymentRequest, RequestOptions? = null, CancellationToken = default)` | `CaptureAuthorizedPaymentRequest`: `AuthorizationId: string required`, `Body: CaptureRequest?`, `PayPalRequestId: string?` | `CaptureRequest`: `Amount: Money?`, `InvoiceId`, `FinalCapture: bool? = false` | `CapturedPayment`: `Id`, `Status`, `Amount`, `SellerReceivableBreakdown.GrossAmount/PaypalFee/NetAmount` | Case A `CaptureAuthorizedPaymentError`: `TryGetError(out Error?)` [400,401,403,404,409,422], `TryGetNoContent(out RawError?)` [500], `TryGetRawError` | none | `map/operations/Payments.md`, `Requests/Payments/CaptureAuthorizedPaymentRequest.cs`, `Models/CapturedPayment.cs`, `Models/SellerReceivableBreakdown.cs` |
| `Payments.VoidPayment` | `VoidPayment(VoidPaymentRequest, RequestOptions? = null, CancellationToken = default)` | `VoidPaymentRequest`: `AuthorizationId: string required`, `Prefer`, `PayPalRequestId` | none | `PaymentAuthorization`: `Id`, `Status` | Case A `VoidPaymentError`: `TryGetError(out Error?)` [401,403,404,409,422], `TryGetNoContent(out RawError?)` [500], `TryGetRawError` | none | `map/operations/Payments.md`, `Requests/Payments/VoidPaymentRequest.cs` |
| `Payments.RefundCapturedPayment` | `RefundCapturedPayment(RefundCapturedPaymentRequest, RequestOptions? = null, CancellationToken = default)` | `RefundCapturedPaymentRequest`: `CaptureId: string required`, `Body: RefundRequest?`, `PayPalRequestId: string?` | `RefundRequest`: `Amount: Money?`, `CustomId: string?`, `InvoiceId`, `NoteToPayer` | `Refund`: `Id`, `Status`, `Amount`, `SellerPayableBreakdown.TotalRefundedAmount` | Case A `RefundCapturedPaymentError`: `TryGetError(out Error?)` [400,401,403,404,409,422], `TryGetNoContent(out RawError?)` [500], `TryGetRawError` | none | `map/operations/Payments.md`, `Requests/Payments/RefundCapturedPaymentRequest.cs`, `Models/RefundRequest.cs`, `Models/Refund.cs` |
| `Vault.CreatePaymentToken` | `CreatePaymentToken(CreatePaymentTokenRequest, RequestOptions? = null, CancellationToken = default)` | `CreatePaymentTokenRequest`: `Body: PaymentTokenRequest required`, `PayPalRequestId: string?` | `PaymentTokenRequest`: `PaymentSource: PaymentTokenRequestPaymentSource required`, `Customer?`; `PaymentTokenRequestPaymentSource`: `Card: PaymentTokenRequestCard?`; `PaymentTokenRequestCard`: `Name`, `Number`, `Expiry`, `SecurityCode`, `Brand`, `BillingAddress` | `PaymentTokenResponse`: `Id`, `PaymentSource.Card.LastDigits/Brand/Expiry/Name` | Case A `CreatePaymentTokenError`: `TryGetErrorPaymentMethodTokens(out ErrorPaymentMethodTokens?)` [400,403,404,422,500], `TryGetRawError` | none | `map/operations/Vault.md`, `Requests/Vault/CreatePaymentTokenRequest.cs`, `Models/PaymentTokenRequest.cs`, `Models/PaymentTokenResponse.cs`, `Models/CardPaymentTokenEntity.cs` |
| `Vault.DeletePaymentToken` | `DeletePaymentToken(DeletePaymentTokenRequest, RequestOptions? = null, CancellationToken = default)` | `DeletePaymentTokenRequest`: `Id: string required` | none | `void` | Case A `DeletePaymentTokenError`: `TryGetErrorPaymentMethodTokens(out ErrorPaymentMethodTokens?)` [400,403,500], `TryGetRawError` | none | `map/operations/Vault.md`, `Requests/Vault/DeletePaymentTokenRequest.cs` |
| `TransactionSearch.SearchTransactions` | `SearchTransactions(SearchTransactionsRequest, RequestOptions? = null, CancellationToken = default)` | `SearchTransactionsRequest`: `StartDate`, `EndDate` required (RFC3339, seconds required, max 31 days); `Page: int = 1`, `PageSize: int = 100` (max 500), `Fields: string = "transaction_info"`, `BalanceAffectingRecordsOnly: string = "Y"` | none | `SearchResponse`: `TransactionDetails[].TransactionInfo.{TransactionId,PaypalReferenceId,PaypalReferenceIdType,TransactionEventCode,TransactionInitiationDate,TransactionAmount,FeeAmount,TransactionStatus,InvoiceId,CustomField}`, `Page`, `TotalItems`, `TotalPages` | Case B `ApiException<RawError>`: `StatusCode`, `ReadAsString()` | none (manual page loop using `Page`/`PageSize`/`TotalPages`) | `map/operations/TransactionSearch.md`, `Requests/TransactionSearch/SearchTransactionsRequest.cs`, `Models/SearchResponse.cs`, `Models/TransactionInformation.cs` |

### Enum values needed

- `CheckoutPaymentIntent.Authorize` (`"AUTHORIZE"`), `CheckoutPaymentIntent.Capture` (`"CAPTURE"`).
- `OrderStatus`: `Created`, `Saved`, `Approved`, `Voided`, `Completed`, `PayerActionRequired`.
- `AuthorizationStatus`: `Created`, `Captured`, `Denied`, `PartiallyCaptured`, `Voided`, `Pending`.
- `CaptureStatus`: `Completed`, `Declined`, `PartiallyRefunded`, `Pending`, `Refunded`, `Failed`.
- `RefundStatus`: `Cancelled`, `Failed`, `Pending`, `Completed`.
- `CardBrand.Visa` etc; `StoreInVaultInstruction.OnSuccess`.
- `TokenType.BillingAgreement` only (so vaulted cards are passed via `CardRequest.VaultId`, not `Token`).

### Client construction / auth / server facts

- `new PayPalServerSdkClient(httpClient, options)`; `HttpClient.Timeout = Timeout.InfiniteTimeSpan`; one long-lived client.
- `options.Oauth2 = new OAuth2ClientCredentials { ClientId, ClientSecret }`; `options.Environment = ServerEnvironment.Sandbox`; `options.Server.Default.Sandbox.BaseUrl = baseUrl` when `PayPal:BaseUrl` set. This override also changes `/v1/oauth2/token` because auth uses `server.Default("/v1/oauth2/token")`.
- `options.Timeout = TimeSpan.FromSeconds(30)` per attempt; `RetryOptions` defaults; per-call `RequestOptions { MaxRetries = 0 }` for writes to avoid resend ambiguity; `Logging` with `LoggerFactory` set explicitly and `LogRequestBody = false`.

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| A saved card id used to pay must be one of the caller's locally stored vault tokens returned by `CreatePaymentToken` | `CreateOrder`/`AuthorizeOrder` ← `CreatePaymentToken` | `PaymentService.PayOrderAsync` checks saved card exists with matching `BuyerId` before calling PayPal; deleted cards are removed locally and rejected |
| A refund total (including distinct keys) must never exceed the captured amount | `RefundCapturedPayment` ← `CaptureAuthorizedPayment` | `PaymentService.RefundAsync` checks `captured - alreadyRefunded - requested >= 0` under per-order lock before calling PayPal |
| An order/card may only be acted on by its owning shopper (operator actions restricted to Administrators) | all order/payment-method endpoints | endpoints resolve caller from JWT `ClaimTypes.Name` and filter/compare `BuyerId`; `[Authorize(Roles = Administrators)]` on fulfil/cancel/reconciliation |

## 3. Trap notes

- OAuth token requests are separate calls with their own timeout/retry bounds; per-call writes may trigger a token fetch. **MUST load dotnet-configuration-resilience**.
- Every non-GET call sends an auto-generated `Idempotency-Key` header; it is not a caller-level key. Use real `PayPalRequestId` where available and local claims. **MUST load dotnet-getting-started**.
- JSON request bodies containing card data are logged verbatim when `LogRequestBody` is on, and `PAY_PAL_SERVER_SDK_LOG=trace` can force it when `LoggerFactory` is null. **MUST load dotnet-configuration-resilience**.
- `ApiException<TError>` catches do not catch transport failures or `ResponseDeserializationException`; a write connection failure leaves outcome unknown and needs re-read reconciliation. **MUST load dotnet-error-handling**.
- A 2xx body that does not match the model throws `ResponseDeserializationException`, not `ApiException<TError>`. **MUST load dotnet-error-handling**.
- Request records are built with object initializers and controller calls take `(request, requestOptions?, cancellationToken?)`; passing cancellation positionally hits `requestOptions`. **MUST load dotnet-calling-endpoints**.
- Enums are open string classes; use static constants and `.Value`/`ToString()`, not C# enums. **MUST load dotnet-models**.
- The SDK client is singleton with a non-rotating handler unless `PooledConnectionLifetime` is configured; credentials are read once at first resolution. **MUST load dotnet-client-initialization**.
- `SearchTransactions` has no SDK pagination helper and max date range 31 days; loop pages and chunk ranges with a page cap. **MUST load dotnet-configuration-resilience**.

## 4. REQUIRED READING

- dotnet-integrate-pay-pal-server-sdk · orchestration
- dotnet-getting-started · map/source grounding and idempotency
- dotnet-client-initialization · DI/singleton/HttpClient lifetime
- dotnet-authentication · OAuth2 credentials and startup fail-fast
- dotnet-calling-endpoints · request records and call shape
- dotnet-models · enums, records, collections
- dotnet-error-handling · Case A/B, transport/deserialization, boundary mapping
- dotnet-configuration-resilience · timeouts, retries, logging, base URL, pagination, unknown outcomes
- dotnet-testing · HttpClient seam tests
- A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | `PayPalSettings` bound from `PayPal` section (with env mapping from `PAYPAL_CLIENT_ID`, `PAYPAL_CLIENT_SECRET`, `PAYPAL_ENVIRONMENT`, `PAYPAL_CURRENCY`, optional `PAYPAL_BASE_URL`), validated in `Program.cs` before `app.Run`; missing/blank `ClientId`/`ClientSecret`/`Currency` throws naming the key without echoing values. |
| 2 | Secret sourcing & rotation | Values come from environment variables/user-secrets; no secret values in repo. Client registered once with `AddPayPalServerSdkClient`/singleton options captured at first resolution; rotation requires restart (documented). |
| 3 | Total timeout budget | `options.Timeout = 30s` per attempt; `PaymentService` wraps every SDK call in linked `CancellationTokenSource` with 60s total budget (request abort linked), passed to all calls including pagination loops. |
| 4 | Write-retry ownership | SDK defaults retry idempotent GETs; write calls use `RequestOptions { MaxRetries = 0 }`; OAuth2 401 re-send remains (one extra send) and is covered by provider idempotency keys/local claims. |
| 5 | Idempotency & ambiguous writes | Local primary-key claims for pay/fulfil/cancel/refund; deterministic `PayPalRequestId` on order/authorize/capture/refund/vault; unknown transport outcomes settled by re-reading `GetOrder`/`GetAuthorizedPayment`/`GetCapturedPayment` and local claim state. |
| 6 | Observability | Structured logs: request operation, eShop order id, PayPal ids, HTTP status, PayPal `debug_id` from error bodies; never card number/CVV/full expiry or request body. |
| 7 | Sensitive data | Card data is in SDK JSON bodies; `LogRequestBody = false`, explicit `LoggerFactory` set, never log DTOs; card details only forwarded to PayPal, never persisted or logged. |
| 8 | Environment selection | `PayPal:Environment` selects `ServerEnvironment.Sandbox` (SDK only declares Sandbox); `PayPal:BaseUrl` when set overrides `options.Server.Default.Sandbox.BaseUrl` for all operations including token request. |
| 9 | Duplicate prevention under concurrency | `PaymentOperationClaim` rows with string primary key (`pay:{orderId}`, `fulfil:{orderId}`, `cancel:{orderId}`, `refund:{orderId}:{key}`) inserted before SDK call; duplicate insert raises `DbUpdateException` and returns existing/conflict. Per-order `SemaphoreSlim` additionally serializes refund balance checks in-process. |
| 10 | Partial results | Reconciliation loops all pages/chunks; response includes `isComplete`/`truncated` and page/transaction counts; hitting safety page cap throws/returns `isComplete=false` with explicit flag. |
| 11 | Unknown outcomes | Catch `SdkConnectionException`/`SdkTimeoutException`/`ResponseDeserializationException` on writes and settle: re-read `GetOrder` (finds authorization/capture/refund by invoice/custom id), `GetAuthorizedPayment`, `GetCapturedPayment`; if still unknown record claim as Unknown and return 502/503 explaining unknown state, not success/failure. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| Pay order | `PaymentOperationClaim` row key `pay:{orderId}` (CatalogContext) | PK duplicate insert (`DbUpdateException`) | catch in `PaymentService.PayOrderAsync` returns existing payment | `PaymentService.TryClaimAsync` then `PaymentService.CreatePayPalOrderWithSettlementAsync` |
| Fulfil order | `PaymentOperationClaim` row key `fulfil:{orderId}` | PK duplicate insert | catch in `PaymentService.FulfilOrderAsync` returns existing fulfilment | `PaymentService.TryClaimAsync` then `PaymentService.CaptureAuthorizationAsync` (after `GetAuthorizationStateAsync`/`ReauthorizeAsync`) |
| Cancel order | `PaymentOperationClaim` row key `cancel:{orderId}` | PK duplicate insert | catch in `PaymentService.CancelOrderAsync` returns existing cancellation | `PaymentService.TryClaimAsync` then `VoidPayment` in `PaymentService.CancelOrderAsync` |
| Refund | `PaymentOperationClaim` row key `refund:{orderId}:{idempotencyKey}` | PK duplicate insert | catch in `PaymentService.RefundOrderAsync` returns existing refund for same key | `PaymentService.TryClaimAsync` then `RefundCapturedPayment` in `PaymentService.RefundOrderAsync` |
| Save card | local `SavedPaymentMethod` insert (no client key; each save creates new card) | n/a (each call intentionally new) | n/a | `SavedCardService.SaveAsync` (calls `CreatePaymentToken`, then inserts local row) |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `SearchTransactions` | manual loop, max 1000 pages per chunk + 31-day chunking | response `isComplete` boolean + `truncated` flag (and warning log); throws if page cap exceeded | `ReconciliationService.FetchChunkAsync` sets `ReconciliationResponse.IsComplete` / `Truncated` |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| Create/Authorize order | `Orders.GetOrder` / `Payments.GetAuthorizedPayment` | `InvoiceId = ESW-{orderId}-{guid}` / `PayPalOrderId` | `PaymentService.PayOrderAsync` + `CreatePayPalOrderWithSettlementAsync` catch | `PayPalPaymentUnitTests.PayOrder_ConnectionFailure_LeavesUnknownClaimAndNoAuthorization` |
| Reauthorize/Capture | `Payments.GetAuthorizedPayment` / `Orders.GetOrder` | `AuthorizationId` / `PayPalOrderId` | `PaymentService.FulfilOrderAsync` catch, `ReauthorizeAsync`, `TrySettleCaptureAsync` | `PayPalPaymentUnitTests.Fulfil_CaptureConnectionFailure_LeavesUnknownClaimAndNoCapture` |
| Void | `Payments.GetAuthorizedPayment` | `AuthorizationId` | `PaymentService.CancelOrderAsync` catch + `TryGetAuthorizationStateAsync` | `PayPalPaymentUnitTests.Cancel_ConnectionFailure_LeavesUnknownClaimAndAuthorizationIntact` |
| Refund | `Orders.GetOrder` | refund `CustomId` derived from payment invoice id + idempotency key | `PaymentService.RefundOrderAsync` catch + `TrySettleRefundFromOrderAsync` | `PayPalPaymentUnitTests.Refund_ConnectionFailure_LeavesUnknownClaimAndNoRefundRecord` |
| Create/Delete vault token | `Vault.GetPaymentToken` / local saved card state | saved token id / local row | `SavedCardService.CreatePaymentTokenWithOneSettlementRetryAsync` and `DeleteAsync` (`TokenExistsAsync`) | `PayPalPaymentUnitTests.SavedCard_CreateConnectionFailure_ReportsUnknownAndStoresNothing` |

## 6. Assumptions & Blockers

- No blockers. Assumptions: `PayPal:Currency` is an ISO-4217 code (default formatting 2 decimals unless zero-decimal currency); operator role is existing `Administrators`; in-memory provider is acceptable for runtime verification as stated in task; shipping address is optional on `POST /api/orders` with a safe default if omitted.

## 7. Source labels

Every row above is sourced from `map/operations/*.md` and the named `src/PayPalServerSdk/**` files. Application design decisions (YOUR CALL — not in the map) settled in code: single-step `CreateOrder` with `payment_source.card` (direct card and saved `vault_id`), unique per-payment invoice/request ids (`PaymentRecord.InvoiceId`) to avoid sandbox cross-run collisions, local claim table + per-order semaphore for duplicate prevention, `AppException` status mapping in `ExceptionMiddleware`, `PaymentService`/`SavedCardService`/`ReconciliationService` boundaries, and reconciliation response shape (`ReconciliationResponse` with `isComplete`, `truncated`, `transactions`, `orders`, `payPalOnly`, `eShopOnly`, `gaps`).
