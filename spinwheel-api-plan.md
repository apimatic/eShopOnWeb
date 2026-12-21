# Spinwheel API plan: eShopOnWeb debt manager (src/PublicApi)

SDK source (plugin-relative): `sdk/dotnet/` (root namespace `SpinwheelApi`). Business rules: `business-rules/` (ids cited as `rule: <id>`).
Repo facts read: endpoints are `MinimalApi.Endpoint` classes (`IEndpoint<IResult, TRequest, ...>`), `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]`, exemplar `src/PublicApi/CatalogItemEndpoints/DeleteCatalogItemEndpoint.cs`; DI in `src/PublicApi/Program.cs`. The JWT (`src/Infrastructure/Identity/IdentityTokenClaimService.cs`) carries only `ClaimTypes.Name` (+ roles), no NameIdentifier; it lives 7 days. Persistence: `AppIdentityDbContext` (Identity), in-memory or SQL Server per `src/Infrastructure/Dependencies.cs`.

## 1. Scope & sequence

| # | Step | Operations |
| --- | --- | --- |
| 1 | Settings, DI, startup validation: bind `Spinwheel:ApiKey`, `Spinwheel:BaseUrl`, `Spinwheel:SecureBaseUrl`; one singleton client. | none |
| 2 | `PUT /api/debts/link {userId}`: confirm the Spinwheel user exists, then persist the link for the JWT caller. | `UserManagement.GetUser` |
| 3 | Debt reader (shared): read the linked user once, flatten the six liability lists into debts (`debtId`, `type`, `balance`, `canBePaid`, `missing`, plus internal refresh eligibility). Used by 3, 4, 5, 6. | `UserManagement.GetUser` |
| 4 | `GET /api/debts`. | `UserManagement.GetUser` |
| 5 | `PUT /api/debts/{debtId}/details`: look debtId up in the step-3 list (absent = 404), map the details onto the one update operation of that debt's type. | `GetUser`, then one of `UpdateCreditCard`, `UpdateAutoLoan`, `UpdateHomeLoan`, `UpdatePersonalLoan`, `UpdateMiscellaneousLiability`, `UpdateStudentLoan` |
| 6 | `POST /api/debts/payable`: per debt in order, run step 5's save in isolation (a failure becomes `saved:false` + `reason`), then one fresh `GetUser` for `canBePaid`. | same as 5 |
| 7 | `POST /api/debts/refresh`: derive the refresh key, find an existing refresh, else start one, poll until terminal or 60 s, answer as step 4. | `GetUser`, `RealTimeData.GetRefreshStatus`, `RealTimeData.RequestLiabilityRefresh` |

Data sources (every list or flag comes from `GetUser`, nothing is invented):

| Field | Source |
| --- | --- |
| debts list | `UserProfileResponse.Data` lists: `CreditCards`, `StudentLoans`, `AutoLoans`, `HomeLoans`, `PersonalLoans`, `MiscellaneousLiabilities` (each nullable list). Type map: creditCard / studentLoan / autoLoan / homeLoan / personalLoan / `miscellaneousLiabilities` -> `other`. |
| debtId | `CreditCardResponse.CreditCardId`, `StudentLoanResponse.StudentLoanId`, `AutoLoanResponse.AutoLoanId`, `HomeLoanResponse.HomeLoanId`, `PersonalLoanResponse.PersonalLoanId`, `MiscellaneousLiabilityResponse.MiscellaneousLiabilityId` |
| balance (dollars) | `BalanceDetails.OutstandingBalance` (`double?`), on all six types (`CreditCardBalanceDetails` on cards, `LiabilityBalanceDetails` elsewhere; `CreditCardResponse.BalanceDetails` is nullable). Spinwheel values are dollars (docs example 7000), no conversion; null balance -> `0` is YOUR CALL, see 6. |
| canBePaid | `Capabilities.Payments.BillPayment.Availability == Availability.Supported`. Capabilities / Payments null (`CreditCardResponse`, `HomeLoanResponse` declare `Capabilities` nullable) -> false. |
| missing | From `Capabilities.Payments.BillPayment` when `Availability == FieldError`: each `FieldErrors[].Field` mapped to `accountNumber` / `billingAddress` / `cardExpiry`; plus `accountNumber` when `Availability == NotSupported` and `Description == Description.AccountNumberVerificationFailed` (rule: `updateCreditCard.7`, `updateCreditCard.8`). Unknown field strings are dropped from `missing` and logged. The exact `Field` strings are `UNVERIFIED` (doc shows `CREDIT_CARD_NUMBER`/`NOT_PRESENT` for realtimeBalance). |
| refresh support | per type, from `Capabilities.Data`: card `RealtimeBalance` (capability `REALTIME_BALANCE`), auto loan `PayoffSummary` (`PAYOFF_SUMMARY`), student loan `LiabilityGroupPayoffQuote` (`LIABILITY_GROUP_PAYOFF_QUOTE`, id from that `Capability.LiabilityGroupId`). Home, personal, other: not refreshable. Supported = `Availability.Supported`; `NotSupported` + `Description.RefreshExhausted` = "refreshed recently" (a third class, see step 7). Rule: `requestLiabilityRefresh.1`. |
| refresh status | `RealTimeData.GetRefreshStatus` by the key in the REPEATS table; `RefreshLiabilitiesResponse.Data[].RefreshTransactionStatus` (`InProgress` / `Completed` / `Failed`). |

Details -> SDK operation (one provider write per debt save; all the debt's supplied fields go into that one request):

| Debt type | Operation | Body built from the details |
| --- | --- | --- |
| creditCard | `UpdateCreditCard` (Secure group) | `UpdateCreditCardRequest.CardProfile = new UpdateCreditCardProfile { AccountNumber, ExpirationDate = new UpdateCreditCardExpirationDate { Month = "MM", Year = "YYYY" } }`; at least one of the two is needed (rule: `updateCreditCard.2`); accountNumber digits only, 6+ digits (rule: `updateCreditCard.3`). `billingAddress` has no field here. |
| studentLoan | `UpdateStudentLoan` (Default) | `UpdateStudentLoanRequest { AccountNumber, Creditor = new CreditorBillingAddress { BillingAddress = new Address {...} } }`. `cardExpiry` has no field here. |
| autoLoan / homeLoan / personalLoan / other | `UpdateAutoLoan` / `UpdateHomeLoan` / `UpdatePersonalLoan` / `UpdateMiscellaneousLiability` (Default) | `UpdateLiabilityRequest { LiabilityProfile = new LiabilityProfileRequest { AccountNumber } }`. Only accountNumber is carried; `billingAddress`, `cardExpiry` have no field. |

A detail the debt's type cannot carry is not silently dropped: the save is refused with a reason (`saved:false` in payable, 422 on the single endpoint). Address -> `Address`: `line1`->`AddressLine1`, `line2`->`AddressLine2`, `city`->`City`, `zip`->`Zip` (exactly 5 chars), `state` -> `SpinwheelApi.Models.Enums.State` resolved only through `TryGetKnownValue` (no public factory); an unknown state is refused with a reason before any call.

## 2. CONTRACT SHEET

> Signatures below are generated code, verbatim: each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer using that record's own property names, never flat arguments.
> Every SDK type is written fully qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Common to every row: trailing parameters `SpinwheelApi.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default`; no-throw sibling `{Op}AsResult`; auth `options.BearerAuth`; no pagination; Case A errors have `TryGetRawError` fallback. Controller types are in `SpinwheelApi.Api`; errors in `SpinwheelApi.Errors`; error payload models in `SpinwheelApi.Models`.

| Controller property | Method signature | Request record (members) | Body model (wire) | Response envelope + fields read | Error case, accessors, payload | Source |
| --- | --- | --- | --- | --- | --- | --- |
| `client.UserManagement` | `Task<SpinwheelApi.Models.UserProfileResponse> GetUser(SpinwheelApi.Requests.UserManagement.GetUserRequest request, ...)` | `UserId: string?`, `ExtUserId: string?`, `LiabilityType: SpinwheelApi.Models.Enums.LiabilityTypeStudentloanCreditcard?`; nothing required. Send exactly `UserId` (rule: `getUser.3`, both is refused). No `unmask` member exists. | none | `Data: SpinwheelApi.Models.UserProfile` (required), within: `UserId`, lists above (`IReadOnlyList<...>?`), `UpdatedOn: double`. Debt rows: `CreditCardResponse` {`CreditCardId`, `CardProfile.CreditCardNumberMasked`, `BalanceDetails?`, `Capabilities?`}; `StudentLoanResponse` {`StudentLoanId`, `BalanceDetails`, `Capabilities`}; `AutoLoanResponse` {`AutoLoanId`,...}; `HomeLoanResponse` {`HomeLoanId`, `Capabilities?`}; `PersonalLoanResponse` {`PersonalLoanId`}; `MiscellaneousLiabilityResponse` {`MiscellaneousLiabilityId`}. Loan profiles carry `AccountNumberLastFour`. | Case A `SpinwheelApi.Errors.GetUserError`: `TryGetBadRequestResponse` [400], `TryGetUnauthorizedResponse` [401], `TryGetNotFoundResponse` [404 user], `TryGetInternalServerErrorResponse` [500]; payload models `SpinwheelApi.Models.*Response` | `map/operations/UserManagement.md` GetUser; `Models/UserProfile.cs`, `Models/CreditCardResponse.cs`, `Models/StudentLoanResponse.cs`, `Models/AutoLoanResponse.cs`, `Models/HomeLoanResponse.cs`, `Models/PersonalLoanResponse.cs`, `Models/MiscellaneousLiabilityResponse.cs` |
| `client.UserManagement` | `UpdateCreditCard(SpinwheelApi.Requests.UserManagement.UpdateCreditCardOperationRequest request, ...)` returns `SpinwheelApi.Models.UpdateCreditCardResponse` | `UserId: string, required`, `CreditCardId: string, required`, `Body: SpinwheelApi.Models.UpdateCreditCardRequest, required` | `CardProfile (cardProfile): SpinwheelApi.Models.UpdateCreditCardProfile, required` -> `AccountNumber (accountNumber): string?` (regex `^[0-9]+$`), `ExpirationDate (expirationDate): SpinwheelApi.Models.UpdateCreditCardExpirationDate?` -> `Month (month): string, required` (`^(0[1-9]|1[0-2])$`), `Year (year): string, required` (`^[0-9]{4}$`). Neither field is marked required, but at least one must be sent (doc comment, rule `updateCreditCard.2`). | success body not read beyond success | Case A `UpdateCreditCardError`: `TryGetBadRequestResponse` [400], `TryGetUnauthorizedResponse` [401], `TryGetNotFoundResponse` [404], `TryGetInternalServerErrorResponse` [500]. **Server group `Secure`** (rule: `updateCreditCard.1`) | `map/operations/UserManagement.md`; `Models/UpdateCreditCardProfile.cs`, `Models/UpdateCreditCardExpirationDate.cs` |
| `client.UserManagement` | `UpdateStudentLoan(SpinwheelApi.Requests.UserManagement.UpdateStudentLoanOperationRequest request, ...)` returns `SpinwheelApi.Models.UserProfileResponse` | `UserId: string, required`, `StudentLoanId: string, required`, `Body: SpinwheelApi.Models.UpdateStudentLoanRequest, required` | `AccountNumber (accountNumber): string?`, `Creditor (creditor): SpinwheelApi.Models.CreditorBillingAddress?` -> `BillingAddress (billingAddress): SpinwheelApi.Models.Address?` -> `AddressLine1 (addressLine1): string, required, max 50`, `AddressLine2 (addressLine2): string?, max 50`, `City (city): string, required, max 50`, `State (state): SpinwheelApi.Models.Enums.State, required`, `Zip (zip): string, required, exactly 5`, `ZipExtension: string?` (4). Nothing required at the body level. | `Data` is the updated user profile | Case A `UpdateStudentLoanError`: 400/401/404/500 accessors as GetUser. Default group | `map/operations/UserManagement.md`; `Models/UpdateStudentLoanRequest.cs`, `Models/CreditorBillingAddress.cs`, `Models/Address.cs` |
| `client.UserManagement` | `UpdateAutoLoan(SpinwheelApi.Requests.UserManagement.UpdateAutoLoanRequest ...)` -> `UpdateAutoLoanResponse`; `UpdateHomeLoan(...UpdateHomeLoanRequest)` -> `UpdateHomeLoanResponse`; `UpdatePersonalLoan(...UpdatePersonalLoanRequest)` -> `UpdatePersonalLoanResponse`; `UpdateMiscellaneousLiability(...UpdateMiscellaneousLiabilityRequest)` -> `UpdateMiscellaneousLiabilityResponse` | `UserId: string, required` + `AutoLoanId` / `HomeLoanId` / `PersonalLoanId` / `MiscellaneousLiabilityId: string, required` + `Body: SpinwheelApi.Models.UpdateLiabilityRequest, required` | `LiabilityProfile (liabilityProfile): SpinwheelApi.Models.LiabilityProfileRequest, required` -> `AccountNumber (accountNumber): string, required` | success only | each Case A (`UpdateAutoLoanError` etc.): 400/401/404/500 accessors. Default group | `map/operations/UserManagement.md`; `Models/UpdateLiabilityRequest.cs`, `Models/LiabilityProfileRequest.cs` |
| `client.RealTimeData` | `RequestLiabilityRefresh(SpinwheelApi.Requests.RealTimeData.RequestLiabilityRefreshRequest request, ...)` returns `SpinwheelApi.Models.RefreshLiabilitiesResponse` | `UserId: string, required`, `Body: SpinwheelApi.Models.RefreshLiabilitiesRequest, required` | `ExtRequestId (extRequestId): string, required` (this is the real key; "must be unique across the refreshes"), `CreditCards (creditCards): IReadOnlyList<RefreshCreditCards>?` (`Id (id): string, required`, `Capabilities (capabilities): IReadOnlyList<SpinwheelApi.Models.Enums.CapabilityRefreshCreditCards>, required`), `AutoLoans (autoLoans): IReadOnlyList<RefreshAutoLoans>?` (`Id`, `Capabilities: IReadOnlyList<CapabilityRefreshAutoLoans>`), `StudentLoans (studentLoans): IReadOnlyList<RefreshStudentLoans>?` (`LiabilityGroupId (liabilityGroupId): string, required`, `Capabilities: IReadOnlyList<CapabilityRefreshStudentLoans>`). At least one of the three lists must be sent (field doc, rule `requestLiabilityRefresh.5`). | `Data: IReadOnlyList<SpinwheelApi.Models.RefreshLiabilitiesTransaction>` -> `RefreshTransactionStatus`, `RefreshTransactionId`, `CreditCardId?`, `LiabilityGroupId?`, `NextEligibleRefreshOn?` | Case A `RequestLiabilityRefreshError`: `TryGetLiabilitiesErrorResponse` [400: NOT_SUPPORTED, unknown liability, extRequestId reused], `TryGetUnauthorizedResponse` [401], `TryGetNotFoundResponse` [404], `TryGetInternalServerErrorResponse` [500]. Default group | `map/operations/RealTimeData.md`; `Models/RefreshLiabilitiesRequest.cs`, `Models/RefreshCreditCards.cs`, `Models/RefreshAutoLoans.cs`, `Models/RefreshStudentLoans.cs`, `Models/RefreshLiabilitiesTransaction.cs`; `Api/RealTimeData.cs` `<remarks>` (asynchronous; poll `GetRefreshStatus` or webhook) |
| `client.RealTimeData` | `GetRefreshStatus(SpinwheelApi.Requests.RealTimeData.GetRefreshStatusRequest request, ...)` returns `SpinwheelApi.Models.RefreshLiabilitiesResponse` | `UserId: string, required`, `ExtRequestId: string, required` | none | `Data[].RefreshTransactionStatus` | Case A `GetRefreshStatusError`: `TryGetBadRequestResponse` [400], `TryGetUnauthorizedResponse` [401], `TryGetNotFoundResponse` [404: no refresh with this extRequestId, rule `getRefreshStatus.2`; also unknown user], `TryGetInternalServerErrorResponse` [500]. Default group. The 404 body tells "no transaction" from "no user" only by its text (`UNVERIFIED`). | `map/operations/RealTimeData.md`; `Api/RealTimeData.cs` `<remarks>` |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| a `debtId` accepted by `PUT /api/debts/{debtId}/details` and by each entry of `POST /api/debts/payable` must be an id of the linked user's own liabilities | `UpdateCreditCard` / `UpdateStudentLoan` / `UpdateAutoLoan` / `UpdateHomeLoan` / `UpdatePersonalLoan` / `UpdateMiscellaneousLiability` <- `GetUser` | the shared debt reader, before any update call (absent -> 404 with reason; in payable -> that debt `saved:false` with reason). It also fixes which of the six update operations applies. |
| a liability id (and student `LiabilityGroupId`) put into `RequestLiabilityRefresh` must be one `GetUser` returned for this user with the capability `Supported` (rule: `requestLiabilityRefresh.1`, `.3`) | `RequestLiabilityRefresh` <- `GetUser` | the refresh service, building the body only from the step-3 list read in the same request |
| the `ExtRequestId` polled by `GetRefreshStatus` must be one a `RequestLiabilityRefresh` for this user accepted (rule: `getRefreshStatus.2`) | `GetRefreshStatus` <- `RequestLiabilityRefresh` | the derived-key probe: a 404 means "never started", never an error |
| the `userId` put into every call is the one this shopper linked | all <- `PUT /api/debts/link` | the link store lookup by JWT identity before any Spinwheel call (no link -> 4xx with reason) |

### Enum value tables needed

| Enum (`SpinwheelApi.Models.Enums.*`, open string; compare with `==`, never a C# enum) | Members used |
| --- | --- |
| `Availability` | `Supported` (SUPPORTED), `NotSupported` (NOT_SUPPORTED), `FieldError` (FIELD_ERROR) |
| `Description` | `RefreshExhausted`, `AccountNumberVerificationFailed` (others exist: InstitutionNotSupported, InstitutionDisabled, NotPrimaryAccountHolder, AccountTerminated, ClosedAccountNoBalance, ClosedAccount, DuplicateOfMatchedLiability) |
| `RefreshTransactionStatus` | `InProgress`, `Completed`, `Failed` |
| `CapabilityRefreshCreditCards` | `RealtimeBalance` (REALTIME_BALANCE), `StatementSummary`, `AnnualPercentageRate` |
| `CapabilityRefreshAutoLoans` | `PayoffSummary` (PAYOFF_SUMMARY) |
| `CapabilityRefreshStudentLoans` | `LiabilityGroupPayoffQuote` (member wraps `LIABILITY_GROUP_PAYOFF_QUOTE`, declared on a wrapped line: read `Models/Enums/CapabilityRefreshStudentLoans.cs` line 14 for the exact value) |
| `State` | resolved via `TryGetKnownValue` (`TypedEnum.cs`); members `Ca`, `Ny`, `Tx`, ... |

### Client construction, auth, server nodes

| Fact | Value | Source |
| --- | --- | --- |
| Client | `new SpinwheelApi.SpinwheelApiClient(HttpClient, SpinwheelApi.SpinwheelApiClientOptions)`; DI `services.AddSpinwheelApiClient(options => ...)` (singleton, returns the named `IHttpClientBuilder`) | `sdk-map.md` |
| Auth | Bearer only: `options.BearerAuth: string?` or `options.BearerAuthProvider: SpinwheelApi.Core.Authentication.CredentialProvider<string>?` = `delegate ValueTask<string?>(CancellationToken)`, asked on every request, wins over the property and over env var `SPINWHEEL_API_BEARER_AUTH` | `Core/Authentication/CredentialProvider.cs`, `dotnet-authentication` |
| Token lifetime | The API key is a long-lived secret: no token endpoint, no expiry, nothing to refresh (rule: `every-request.6`). Do not build a token exchange. The only credential lifetime issue is rotation of the key itself. | `business-rules/every-request.md` |
| Environment | `options.Environment = SpinwheelApi.Servers.ServerEnvironment.Sandbox` (default); captured once at construction | `Servers/ServerEnvironment.cs` |
| Server groups | `Default` sandbox `https://sandbox-api.spinwheel.io`, override `options.Server.Default.Sandbox.BaseUrl`; `Secure` sandbox `https://secure-sandbox-api.spinwheel.io`, override `options.Server.Secure.Sandbox.BaseUrl`. `Spinwheel:BaseUrl` -> the Default override, `Spinwheel:SecureBaseUrl` -> the Secure override, each set only when non-blank, verbatim. Scope touches Default (all but `UpdateCreditCard`) and Secure (`UpdateCreditCard`). | `sdk-map.md` Servers & auth |
| Retry defaults | `MaxRetries 3`, `Delay 1s`, `Timeout 100s` per attempt; PUT/GET retried on 5xx and transport errors, POST/PATCH only on 408/425/429/503 | `sdk-map.md` |
| Note | `GetExtendedCardProfile` (`UserManagement`) is the only SDK read of card expiry; the docs say only the secure host returns `expirationDate`, but the map lists it on the Default group (no `Server group` bullet). It is therefore not usable as a read-back for expiry. | `map/operations/UserManagement.md`, rule `getExtendedCardProfile.1` |

## 3. Trap notes

| Step | Hazard (cost) | Skill |
| --- | --- | --- |
| 1 | Credential property, provider and env var each override one another; a blank key surfaces first as `AuthSchemeException` on a request. Which of them a weeks-long process re-reads differs. | MUST load spinwheel-api:dotnet-authentication |
| 1 | The DI extension runs `configure` once, registers a singleton with an infinite-lifetime handler: DNS never refreshes, option edits after build are ignored (and `Environment` and `Server` are read at different times). | MUST load spinwheel-api:dotnet-client-initialization |
| 2-7 | `Timeout` is per attempt, and the retry rules differ by verb; a handler that makes several calls multiplies them. Nothing but the token you pass bounds the whole call. | MUST load spinwheel-api:dotnet-configuration-resilience |
| 5, 6 | The update operations are 200-or-throw: every 4xx surfaces as an exception whose accessors differ per operation; one failure must not end a loop over debts. | MUST load spinwheel-api:dotnet-error-handling |
| 3 | Many liability members are nullable (`Capabilities`, `BalanceDetails`, whole lists) and enums are open classes, not C# enums; `State` has no public factory. | MUST load spinwheel-api:dotnet-models |
| 2-7 | Operation call shapes, request-record initialisers, `requestOptions` and cancellation argument order. | MUST load spinwheel-api:dotnet-calling-endpoints |
| 7 | The in-process turn dictionary in `Converge` keeps one entry per key forever; the app runs for weeks. | MUST load spinwheel-api:dotnet-configuration-resilience |
| all | Writing tests with a stubbed `HttpClient`, faking the 60 s clock. | MUST load spinwheel-api:dotnet-testing |

## 4. REQUIRED READING

Load before implementation starts, each plugin-qualified:

- `spinwheel-api:dotnet-getting-started` · map lookup, idempotency and sensitive-data rules (all steps)
- `spinwheel-api:dotnet-client-initialization` · step 1 (client, DI, HttpClient lifetime)
- `spinwheel-api:dotnet-authentication` · step 1 (credential provider, startup check)
- `spinwheel-api:dotnet-calling-endpoints` · steps 2-7 (request records, call shapes)
- `spinwheel-api:dotnet-models` · steps 3, 5 (nullable members, open enums, `State`)
- `spinwheel-api:dotnet-error-handling` · steps 2-7 (always listed)
- `spinwheel-api:dotnet-configuration-resilience` · steps 1, 5-7 (retries, budget, `Converge`)
- `spinwheel-api:dotnet-testing` · tests

| Hazard | Row |
| --- | --- |
| a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`). | verbatim |

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | The key is read from `Spinwheel:ApiKey` (not the SDK's `SPINWHEEL_API_BEARER_AUTH`). Bind a settings type with `ValidateOnStart()` and a non-blank check on `ApiKey`; the host refuses to boot when it is missing or blank. `BaseUrl` and `SecureBaseUrl` are optional: when present they must parse as absolute http(s) URLs or the host refuses to start. The message names the key `Spinwheel:ApiKey`, never a value. |
| 2 | Secret sourcing & rotation | Source: `IConfiguration` key `Spinwheel:ApiKey` (user-secrets, filled by the main agent from the environment variable named in the task; never a file in the repo). Set `options.BearerAuthProvider` to a delegate reading `IOptionsMonitor<settings>.CurrentValue.ApiKey` on every request, so a reloadable source (user-secrets/JSON with reload, a vault provider) takes effect without a restart; a source that is read once (a process environment variable) still needs a restart. The delegate returning null/blank is the `AuthSchemeException` path, mapped to a 5xx not a 4xx. Do not use `BearerAuth` (frozen at first resolve). `YOUR CALL — not in the map`: provider over a static string. |
| 3 | Total timeout budget | Per attempt `options.Timeout = 10 s`; `HttpClient.Timeout = Timeout.InfiniteTimeSpan`. Reads (`GetUser`, `GetRefreshStatus`): budget 20 s linked to `HttpContext.RequestAborted`. Single-debt save: 20 s budget on `CancellationToken.None`. Payable: one 20 s budget per debt save + 20 s for the final read (N debts bounded by the request body cap, set to 25 debts max, over which 400). Refresh: readiness deadline 60 s from request entry covering probes, the refresh write and polling; the final debts read is outside it with its own 20 s. Enforced in the single service class that fronts the SDK. The mobile app's own client timeout is not given (`UNVERIFIED`); retries by the app are covered by REPEATS. |
| 4 | Write-retry ownership | The SDK may resend a POST/PATCH only on 408/425/429/503, and PUT-class verbs on 5xx/transport. All writes here are `PATCH`/`POST`: set `RequestOptions { MaxRetries = 0 }` per write call so the application's `Converge` owns the repeat, and reads keep the default retries. The `Retry-After`/429 path is handled by the app boundary as a 503-style failure, not retried by the write. |
| 5 | Idempotency & ambiguous writes | `RequestLiabilityRefresh`: real key = `Body.ExtRequestId` (derived, see REPEATS). The six update operations have no key member on their request records; the `Idempotency-Key` header is `Guid.NewGuid()` and is NOT a key. Their settle path is REPEATS (set-to-value). |
| 6 | Observability | `Information`: one line per endpoint outcome (endpoint, shopper's Spinwheel userId hashed, debt count, refresh key and attempt, outcome). `Warning`: a mapped provider refusal. `Error`: unexpected exception. The provider error bodies carry `status.code`/`status.desc`/`status.messages[].desc` (rule: `every-request.8`): log `desc` and `messages[].desc` only for refusals that do not echo request fields. No request body, account number or address is ever logged. |
| 7 | Sensitive data | Yes: account numbers, card expiry, billing address go out in request bodies. `options.Logging.LogRequestBody = false` (JSON bodies are logged verbatim, unredacted), `LogRequestHeaders = false`, `Logging.LoggerFactory` assigned explicitly (do not leave the `SPINWHEEL_API_LOG` env var armable; `trace` would force body logging on), the app's own logs and exception handler never echo the details payload. Provider message text may contain the rejected value (`UNVERIFIED`): surface only a fixed reason per class of refusal to the caller. |
| 8 | Environment selection | Test traffic uses `ServerEnvironment.Sandbox` (the SDK default and the only one this task uses): Default group `https://sandbox-api.spinwheel.io`, Secure group `https://secure-sandbox-api.spinwheel.io`. `Spinwheel:BaseUrl` replaces the Default group address, `Spinwheel:SecureBaseUrl` replaces the Secure group address, each verbatim. A production deployment would need both `ServerEnvironment.Production` and its own key as a pair (rule: `every-request.5`); out of scope here. |
| 9 | Repeats & races | See REPEATS. |
| 10 | Partial results | `GetUser` returns whole lists, no paging; status 206 means partial profile data (rule: `getUser.6`): treat a 206 as complete only if the lists are present, otherwise answer 503-class with a reason rather than a truncated debts list (`UNVERIFIED`: the SDK returns the same type for 200 and 206, status is only on `GetUserAsResult`; use `GetUserAsResult` for the debt reader). Payable answers every debt sent. |
| 11 | Unknown outcomes | See REPEATS. |

**REPEATS**

| Write | The key | How the provider shows it is done | Where in the code |
| --- | --- | --- | --- |
| `PUT /api/debts/link` | shopper identity (JWT `ClaimTypes.Name`) + Spinwheel `userId` | no provider write: `GetUser` is a read. Repeating `PUT` with the same id leaves the stored link equal and answers 200; replacing a link with a different id is also 200. | `LinkDebtUserEndpoint` + `DebtLinkStore.SetAsync` |
| `UpdateCreditCard` / `UpdateStudentLoan` / `UpdateAutoLoan` / `UpdateHomeLoan` / `UpdatePersonalLoan` / `UpdateMiscellaneousLiability` (single save and each payable entry) | shopper + `debtId` + the field set being saved | The update is a set-to-value patch, so a repeat of the same body leaves the provider in the same state. Find, before writing, through `GetUser`: the debt exists; for an account number, `AccountNumberLastFour` (loans) or the tail of `CardProfile.CreditCardNumberMasked` (cards) equals the submitted number's last four AND `accountNumber` is not in `missing`: then the field counts as done and no write is made. Expiry and billing address have no SDK read-back (`UNVERIFIED`, see 6), so for them the settle is the same patch re-sent (harmless set-to-value, still one provider state). Wrapped by the `Converge` helper keyed `{userId}:{debtId}`; after a refusal or transport failure `find` runs again and an equal state is the success. | `SpinwheelDebtService.SaveDetailsAsync` (per-debt `KeyedLock`, `MaxRetries=0`, one re-send of the set-to-value patch after a dropped connection; the last-four find step was not built, so an identical repeat re-sends the patch) |
| `RequestLiabilityRefresh` | `extRequestId` derived deterministically (below) | `GetRefreshStatus(userId, extRequestId)`: found `InProgress` = in flight, pick it up; found all-terminal `Completed` = done, success; `404` = never started, free to write. A write refused with 400 "extRequestId already done" runs `find` again and answers with what the provider holds. The `Converge` helper keyed `refresh:{userId}`. No local claim row or marker is stored. | `SpinwheelDebtService.RefreshAsync` (`KeyedLock` `refresh:{userId}`, probe, `StartAsync`, re-probe after a refusal) |

Refresh key, step by step (all state is the provider's record plus the `GetUser` snapshot; `YOUR CALL — not in the map`):
1. Read `GetUser` and list refreshable liabilities with capability `Supported`, or `NotSupported`+`RefreshExhausted`. `generation` = `HEX(SHA-256("{userId}|{sorted ids of refreshable liabilities}|{maximum BalanceDetails.UpdatedOn / PayoffSummary updatedOn among them}"))`, first 32 hex chars. While a refresh is running the snapshot does not change, so every repeat and every other tab derives the same generation; after a COMPLETED refresh the timestamps move and a fresh generation starts. `extRequestId = "eshop-" + generation + "-" + n`, `n` from 0.
2. Probe `n = 0, 1, ...` with `GetRefreshStatus` (cap 5): 404 -> `n` is free; any transaction `InProgress` -> wait on it (this is the pick-up: the 409 "still running" request and the next request both land here); all `Completed` -> already refreshed, answer success; `Failed` -> try `n+1` (a failed attempt is not a success and the key is spent, rule `requestLiabilityRefresh.4`).
3. If nothing is eligible and no liability is exhausted: 409 "nothing to refresh". If nothing is `Supported` but some are `RefreshExhausted`: the refresh was already done inside the provider's window, answer success with the debts (a repeat must not turn into a 409).
4. Write the refresh with that `extRequestId` and only the `Supported` liabilities, then poll `GetRefreshStatus` every 2 s until no transaction is `InProgress`, or the 60 s deadline: then 409 "still running".
5. A terminal `Failed` from our own attempt: answer the debts list (earlier values are retained, rule `requestLiabilityRefresh.12`). `Completed`: re-read `GetUser` (rule `requestLiabilityRefresh.13`) and answer.

**PAGED READS**: none.

## 6. Assumptions & Blockers

Blockers:

- **B1 (REPEATS, expiry and address).** The SDK offers no read of the saved card expiry or billing address for a debt (`GetUser` carries masked number / last four only; `GetExtendedCardProfile` would carry expiry but the docs say only the secure host returns it and the map lists it on the Default group). For these two fields the "find, a record found is the success" step cannot be done; the plan settles a repeat by re-sending the identical set-to-value patch, so a repeat can reach the provider a second time (same final state, still success to the caller). If strictly one provider write is required for expiry/address, that is not achievable with this SDK.
- **B2 (refresh in flight).** The SDK has no operation that lists refreshes or reports an in-flight refresh by user; discovery works only through the derived `extRequestId` above. It assumes the snapshot's `updatedOn` timestamps stay constant while a refresh runs and change when it completes (`UNVERIFIED`; rule `getRefreshStatus.1` says status polling returns no values). If the sandbox leaves timestamps unchanged after COMPLETED, a repeat finds `Completed` at the same key and answers success (also correct). If they change while IN_PROGRESS, the pick-up misses and a second refresh is started.

Assumptions:

- A1 `UNVERIFIED`: `GetRefreshStatus` answers 404 for an unknown extRequestId (rule `getRefreshStatus.2`); the body text distinguishing unknown user from unknown refresh is not typed.
- A2 `UNVERIFIED`: extRequestId length/charset limits are not in the SDK; a short hex key is used.
- A3 `UNVERIFIED`: the exact `FieldErrors[].Field` strings; debtIds are unique across liability types (a duplicate across types makes the lookup ambiguous: first match wins and is logged).
- A4 `YOUR CALL — not in the map`: "refreshable" is card `RealtimeBalance`, auto `PayoffSummary`, student `LiabilityGroupPayoffQuote`; home/personal/other never support refresh. APR and statement capabilities are not requested.
- A5 `YOUR CALL — not in the map`: link persistence. Store the Spinwheel `userId` as an ASP.NET Identity user claim (custom claim type, one per user, replaced on re-link) in `AppIdentityDbContext` via `UserManager<ApplicationUser>`: no migration, survives restarts on SQL Server. With `UseOnlyInMemoryDatabase=true` (this repo's default dev mode, `src/Infrastructure/Dependencies.cs`) the link, like every Identity user, is lost on restart; that is a deployment property, not a code choice. The caller is found by JWT `ClaimTypes.Name` (the only identity claim the token has; read from the principal, confirmed in `IdentityTokenClaimService.cs`).
- A6 `YOUR CALL — not in the map`: link ownership cannot be proven (the task links by a bare id); only existence is checked via `GetUser` (404 from Spinwheel -> 404 "Spinwheel user not found"). A different shopper linking the same Spinwheel user is not blocked.
- A7 `YOUR CALL — not in the map`: a debt whose `OutstandingBalance` is null reports `balance: 0`; an unknown `Description`/`Availability` value (open enums) counts as not payable.
- A8 `YOUR CALL — not in the map`: error mapping at the app boundary: no link -> 409-free 4xx (400 "link a Spinwheel user first"); invalid body -> 400; Spinwheel 404 for the debt -> 404; Spinwheel 4xx refusal on a save -> `saved:false` (payable) or 422 with a fixed reason (single save); 429/5xx/timeouts after the budget -> 503 with a reason, never a success.
- A9 Expiry parsing: `cardExpiry` `MM/YYYY` is split in the app into `Month`/`Year` and validated against the SDK's own patterns before any call; a details body with none of the three fields is 400.
- A10 Refresh when there are zero debts at all: 409 "nothing to refresh".
- A11 `UNVERIFIED`: only the sandbox default test user (rule `every-request.15`) is assumed; an unconnected user returns no liability lists (rule `getUser.51`: debt profile must have been requested; the linked user is "already connected" per the task, a Debt Profile is not ordered by this plan).

## 7. Decisions settled at implementation (every `YOUR CALL` above)

- Credential provider over static string: `SpinwheelServiceCollectionExtensions.AddSpinwheelDebts` (`BearerAuthProvider` reads `IOptionsMonitor`, startup `ValidateOnStart`).
- Refresh key, refreshable capabilities (A4), balance 0 when null (A7): `SpinwheelDebtService.Generation` / `ToSnapshot`.
- Link persistence (A5): Identity user claim `spinwheel_user_id`, `DebtLinkStore`. Link ownership is not proven (A6).
- Error mapping (A8): `SpinwheelDebtService.Map`. No link is a 400, not a 409, so the refresh 409s stay unambiguous.
- Not verified live: the sandbox key gets 403 on every Connect endpoint and no Spinwheel user id was supplied, so only the unknown-user path (404) ran against the sandbox. Debt reads, saves and refresh are untested live. `FieldErrors[].Field` mapping is heuristic.
