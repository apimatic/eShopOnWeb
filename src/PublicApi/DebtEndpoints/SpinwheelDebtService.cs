using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SpinwheelApi;
using SpinwheelApi.Core;
using SpinwheelApi.Core.Exceptions;
using SpinwheelApi.Models;
using SpinwheelApi.Models.Enums;
using SpinwheelApi.Requests.RealTimeData;
using SpinwheelApi.Requests.UserManagement;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// The one place that talks to Spinwheel for the debt manager. Every SDK failure leaves here as a
/// <see cref="DebtException"/> carrying a caller-safe reason.
/// </summary>
public class SpinwheelDebtService
{
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RefreshDeadline = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private const int MaxRefreshAttempts = 10;
    private const int MaxPayableDebts = 25;

    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly SpinwheelApiClient _client;
    private readonly KeyedLock _locks;
    private readonly ILogger<SpinwheelDebtService> _logger;

    public SpinwheelDebtService(SpinwheelApiClient client, KeyedLock locks, ILogger<SpinwheelDebtService> logger)
    {
        _client = client;
        _locks = locks;
        _logger = logger;
    }

    public static int MaxPayable => MaxPayableDebts;

    // ---------------------------------------------------------------- link

    /// <summary>Confirms the Spinwheel user exists.</summary>
    public async Task EnsureUserExistsAsync(string userId, CancellationToken ct)
    {
        await ReadSnapshotAsync(userId, ct);
    }

    // ---------------------------------------------------------------- reads

    public async Task<DebtSnapshot> ReadSnapshotAsync(string userId, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(ReadBudget);
        return await Guard(async () =>
        {
            var response = await _client.UserManagement.GetUser(new GetUserRequest { UserId = userId }, cancellationToken: cts.Token);
            return ToSnapshot(response.Data);
        }, notFound: "The linked Spinwheel user was not found.");
    }

    private static DebtSnapshot ToSnapshot(UserProfile profile)
    {
        var debts = new List<DebtRecord>();
        foreach (var c in profile.CreditCards ?? [])
        {
            debts.Add(Build(c.CreditCardId, "creditCard", c.BalanceDetails?.OutstandingBalance, c.Capabilities,
                RefreshKind.CreditCard, c.Capabilities?.Data?.RealtimeBalance, c.UpdatedOn, c.BalanceDetails?.UpdatedOn));
        }
        foreach (var l in profile.StudentLoans ?? [])
        {
            debts.Add(Build(l.StudentLoanId, "studentLoan", l.BalanceDetails?.OutstandingBalance, l.Capabilities,
                RefreshKind.StudentLoan, l.Capabilities?.Data?.LiabilityGroupPayoffQuote, l.UpdatedOn, l.BalanceDetails?.UpdatedOn));
        }
        foreach (var l in profile.AutoLoans ?? [])
        {
            debts.Add(Build(l.AutoLoanId, "autoLoan", l.BalanceDetails?.OutstandingBalance, l.Capabilities,
                RefreshKind.AutoLoan, l.Capabilities?.Data?.PayoffSummary, l.UpdatedOn, l.BalanceDetails?.UpdatedOn));
        }
        foreach (var l in profile.HomeLoans ?? [])
        {
            debts.Add(Build(l.HomeLoanId, "homeLoan", l.BalanceDetails?.OutstandingBalance, l.Capabilities,
                RefreshKind.None, null, l.UpdatedOn, l.BalanceDetails?.UpdatedOn));
        }
        foreach (var l in profile.PersonalLoans ?? [])
        {
            debts.Add(Build(l.PersonalLoanId, "personalLoan", l.BalanceDetails?.OutstandingBalance, l.Capabilities,
                RefreshKind.None, null, l.UpdatedOn, l.BalanceDetails?.UpdatedOn));
        }
        foreach (var l in profile.MiscellaneousLiabilities ?? [])
        {
            debts.Add(Build(l.MiscellaneousLiabilityId, "other", l.BalanceDetails?.OutstandingBalance, l.Capabilities,
                RefreshKind.None, null, l.UpdatedOn, l.BalanceDetails?.UpdatedOn));
        }
        return new DebtSnapshot { UserId = profile.UserId, Debts = debts };
    }

    private static DebtRecord Build(string id, string type, double? balance, CapabilityMatrix? caps,
        RefreshKind kind, Capability? refreshCap, double? updatedOn, double? balanceUpdatedOn)
    {
        var bill = caps?.Payments?.BillPayment;
        var dto = new DebtDto
        {
            DebtId = id,
            Type = type,
            Balance = balance ?? 0,
            CanBePaid = bill is not null && bill.Availability == Availability.Supported,
            Missing = MissingOf(bill),
        };
        var supported = kind != RefreshKind.None && refreshCap is not null && refreshCap.Availability == Availability.Supported;
        var exhausted = kind != RefreshKind.None && refreshCap is not null
            && refreshCap.Availability == Availability.NotSupported
            && refreshCap.Description is not null && refreshCap.Description == Description.RefreshExhausted;
        return new DebtRecord(dto, kind, supported, exhausted, refreshCap?.LiabilityGroupId,
            Math.Max(updatedOn ?? 0, balanceUpdatedOn ?? 0));
    }

    private static List<string> MissingOf(Capability? bill)
    {
        var missing = new List<string>();
        if (bill is null) return missing;
        if (bill.Availability == Availability.FieldError)
        {
            foreach (var fe in bill.FieldErrors ?? [])
            {
                var name = MapField(fe.Field);
                if (name is not null && !missing.Contains(name)) missing.Add(name);
            }
        }
        else if (bill.Availability == Availability.NotSupported
                 && bill.Description is not null && bill.Description == Description.AccountNumberVerificationFailed)
        {
            missing.Add("accountNumber");
        }
        return missing;
    }

    private static string? MapField(string field)
    {
        var f = field.ToUpperInvariant();
        if (f.Contains("EXPIR")) return "cardExpiry";
        if (f.Contains("ADDRESS") || f.Contains("ZIP") || f.Contains("CITY") || f.Contains("STATE")) return "billingAddress";
        if (f.Contains("ACCOUNT") || f.Contains("CARD_NUMBER") || f.Contains("CARDNUMBER")) return "accountNumber";
        return null;
    }

    // ---------------------------------------------------------------- details

    public static string? ValidateDetails(DebtDetails? d)
    {
        if (d is null || (d.AccountNumber is null && d.BillingAddress is null && d.CardExpiry is null))
            return "Give at least one of accountNumber, billingAddress and cardExpiry.";
        if (d.AccountNumber is not null && !Regex.IsMatch(d.AccountNumber, "^[0-9]{6,}$"))
            return "accountNumber must be digits only, at least 6.";
        if (d.CardExpiry is not null && !Regex.IsMatch(d.CardExpiry, "^(0[1-9]|1[0-2])/[0-9]{4}$"))
            return "cardExpiry must be MM/YYYY.";
        if (d.BillingAddress is { } a)
        {
            if (string.IsNullOrWhiteSpace(a.Line1) || string.IsNullOrWhiteSpace(a.City)
                || string.IsNullOrWhiteSpace(a.State) || string.IsNullOrWhiteSpace(a.Zip))
                return "billingAddress needs line1, city, state and zip.";
            if (!Regex.IsMatch(a.Zip, "^[0-9]{5}$")) return "billingAddress.zip must be 5 digits.";
            if (a.Line1.Length > 50 || a.City.Length > 50 || (a.Line2?.Length ?? 0) > 50)
                return "billingAddress lines and city are at most 50 characters.";
            if (!SpinwheelApi.Models.Enums.State.TryGetKnownValue(a.State.Trim().ToUpperInvariant(), out var st) || st is null)
                return "billingAddress.state is not a known state code.";
        }
        return null;
    }

    /// <summary>Saves the details of one debt of the snapshot's user: one provider write.</summary>
    public async Task SaveDetailsAsync(DebtSnapshot snapshot, string debtId, DebtDetails details)
    {
        var debt = snapshot.Debts.FirstOrDefault(d => d.Dto.DebtId == debtId)
                   ?? throw new DebtException(404, "Spinwheel does not know this debt.");
        var invalid = ValidateDetails(details);
        if (invalid is not null) throw new DebtException(400, invalid);

        var userId = snapshot.UserId;
        var type = debt.Dto.Type;
        if (type != "creditCard" && details.CardExpiry is not null)
            throw new DebtException(422, "A card expiry can only be saved for a credit card.");
        if (type == "creditCard" && details.BillingAddress is not null)
            throw new DebtException(422, "A billing address cannot be saved for a credit card.");
        if (type != "studentLoan" && details.BillingAddress is not null)
            throw new DebtException(422, "A billing address can only be saved for a student loan.");
        if (type != "creditCard" && type != "studentLoan" && details.AccountNumber is null)
            throw new DebtException(422, "Only the account number can be saved for this type of debt.");

        // One at a time per debt in this process; the write is a set-to-value patch, so a repeat is harmless.
        using var turn = await AcquireAsync($"details:{userId}:{debtId}");
        using var cts = new CancellationTokenSource(WriteBudget);
        var ct = cts.Token;

        await Guard(async () =>
        {
            try
            {
                await WriteAsync(userId, debtId, type, details, ct);
            }
            catch (SdkConnectionException)
            {
                // Outcome unknown. Same set-to-value patch again: the provider ends in the same state.
                await WriteAsync(userId, debtId, type, details, ct);
            }
            return 0;
        }, notFound: "Spinwheel does not know this debt.", refusal: "Spinwheel did not accept these details.");
    }


    private async Task<IDisposable> AcquireAsync(string key)
    {
        using var cts = new CancellationTokenSource(WriteBudget);
        try { return await _locks.AcquireAsync(key, cts.Token); }
        catch (OperationCanceledException) { throw new DebtException(503, "Spinwheel is busy with an earlier request for this debt; try again."); }
    }

    private async Task WriteAsync(string userId, string debtId, string type, DebtDetails d, CancellationToken ct)
    {
        switch (type)
        {
            case "creditCard":
            {
                var profile = new UpdateCreditCardProfile { AccountNumber = d.AccountNumber };
                if (d.CardExpiry is not null)
                {
                    var parts = d.CardExpiry.Split('/');
                    profile = profile with { ExpirationDate = new UpdateCreditCardExpirationDate { Month = parts[0], Year = parts[1] } };
                }
                await _client.UserManagement.UpdateCreditCard(new UpdateCreditCardOperationRequest
                {
                    UserId = userId,
                    CreditCardId = debtId,
                    Body = new SpinwheelApi.Models.UpdateCreditCardRequest { CardProfile = profile },
                }, NoRetry, ct);
                break;
            }
            case "studentLoan":
            {
                var body = new UpdateStudentLoanRequest { AccountNumber = d.AccountNumber };
                if (d.BillingAddress is { } a)
                {
                    SpinwheelApi.Models.Enums.State.TryGetKnownValue(a.State!.Trim().ToUpperInvariant(), out var st);
                    body = body with
                    {
                        Creditor = new CreditorBillingAddress
                        {
                            BillingAddress = new Address
                            {
                                AddressLine1 = a.Line1!, AddressLine2 = a.Line2, City = a.City!, State = st!, Zip = a.Zip!,
                            },
                        },
                    };
                }
                await _client.UserManagement.UpdateStudentLoan(new UpdateStudentLoanOperationRequest
                {
                    UserId = userId, StudentLoanId = debtId, Body = body,
                }, NoRetry, ct);
                break;
            }
            default:
            {
                var body = new UpdateLiabilityRequest { LiabilityProfile = new LiabilityProfileRequest { AccountNumber = d.AccountNumber! } };
                switch (type)
                {
                    case "autoLoan":
                        await _client.UserManagement.UpdateAutoLoan(new UpdateAutoLoanRequest { UserId = userId, AutoLoanId = debtId, Body = body }, NoRetry, ct);
                        break;
                    case "homeLoan":
                        await _client.UserManagement.UpdateHomeLoan(new UpdateHomeLoanRequest { UserId = userId, HomeLoanId = debtId, Body = body }, NoRetry, ct);
                        break;
                    case "personalLoan":
                        await _client.UserManagement.UpdatePersonalLoan(new UpdatePersonalLoanRequest { UserId = userId, PersonalLoanId = debtId, Body = body }, NoRetry, ct);
                        break;
                    default:
                        await _client.UserManagement.UpdateMiscellaneousLiability(new UpdateMiscellaneousLiabilityRequest { UserId = userId, MiscellaneousLiabilityId = debtId, Body = body }, NoRetry, ct);
                        break;
                }
                break;
            }
        }
    }

    // ---------------------------------------------------------------- refresh

    public async Task<DebtSnapshot> RefreshAsync(string userId, CancellationToken requestAborted)
    {
        var started = DateTimeOffset.UtcNow;
        using var deadline = new CancellationTokenSource(RefreshDeadline);
        var token = deadline.Token;

        IDisposable turn;
        try { turn = await _locks.AcquireAsync($"refresh:{userId}", token); }
        catch (OperationCanceledException) { throw StillRunning(); }

        using (turn)
        {
            var snapshot = await ReadWithin(userId, token);
            var targets = snapshot.Debts.Where(d => d.RefreshSupported).ToList();
            if (targets.Count == 0)
            {
                if (snapshot.Debts.Any(d => d.RefreshExhausted))
                    return snapshot; // already refreshed inside the provider's window
                throw new DebtException(409, "There is nothing to refresh: none of your debts supports a balance refresh.");
            }

            var generation = Generation(userId, targets);
            var refreshed = false;
            try
            {
                for (var n = 0; n < MaxRefreshAttempts && !refreshed; n++)
                {
                    var extRequestId = $"eshop-{generation}-{n}";
                    var state = await ProbeAsync(userId, extRequestId, token);
                    if (state == RefreshState.Missing)
                    {
                        await StartAsync(userId, extRequestId, targets, token);
                        state = await ProbeAsync(userId, extRequestId, token);
                        if (state == RefreshState.Missing) state = RefreshState.InProgress;
                    }
                    if (state == RefreshState.Failed) continue;
                    state = await WaitAsync(userId, extRequestId, state, token);
                    if (state == RefreshState.Failed) continue;
                    refreshed = true;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw StillRunning();
            }
            if (!refreshed)
                throw new DebtException(503, "Spinwheel could not complete the refresh; your earlier balances are unchanged.");
        }

        return await ReadSnapshotAsync(userId, requestAborted);
    }

    private static DebtException StillRunning() =>
        new(409, "The refresh is still running; ask again shortly and it will pick up the same refresh.");

    private async Task<DebtSnapshot> ReadWithin(string userId, CancellationToken token)
    {
        try
        {
            return await Guard(async () =>
            {
                var r = await _client.UserManagement.GetUser(new GetUserRequest { UserId = userId }, cancellationToken: token);
                return ToSnapshot(r.Data);
            }, notFound: "The linked Spinwheel user was not found.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw StillRunning(); }
    }

    private enum RefreshState { Missing, InProgress, Completed, Failed }

    private async Task<RefreshState> ProbeAsync(string userId, string extRequestId, CancellationToken ct)
    {
        try
        {
            var r = await _client.RealTimeData.GetRefreshStatus(
                new GetRefreshStatusRequest { UserId = userId, ExtRequestId = extRequestId }, cancellationToken: ct);
            if (r.Data.Count == 0) return RefreshState.Missing;
            if (r.Data.Any(t => t.RefreshTransactionStatus == RefreshTransactionStatus.InProgress)) return RefreshState.InProgress;
            if (r.Data.Any(t => t.RefreshTransactionStatus == RefreshTransactionStatus.Completed)) return RefreshState.Completed;
            return RefreshState.Failed;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return RefreshState.Missing;
        }
        catch (ApiException ex)
        {
            throw Map(ex);
        }
        catch (SdkException ex) when (ex is not ApiException)
        {
            throw Transport(ex);
        }
    }

    private async Task StartAsync(string userId, string extRequestId, List<DebtRecord> targets, CancellationToken ct)
    {
        var body = new RefreshLiabilitiesRequest
        {
            ExtRequestId = extRequestId,
            CreditCards = targets.Where(t => t.Refresh == RefreshKind.CreditCard).Select(t => new RefreshCreditCards
            {
                Id = t.Dto.DebtId, Capabilities = [CapabilityRefreshCreditCards.RealtimeBalance],
            }).ToList() is { Count: > 0 } cc ? cc : null,
            AutoLoans = targets.Where(t => t.Refresh == RefreshKind.AutoLoan).Select(t => new RefreshAutoLoans
            {
                Id = t.Dto.DebtId, Capabilities = [CapabilityRefreshAutoLoans.PayoffSummary],
            }).ToList() is { Count: > 0 } al ? al : null,
            StudentLoans = targets.Where(t => t.Refresh == RefreshKind.StudentLoan && t.LiabilityGroupId is not null)
                .Select(t => t.LiabilityGroupId!).Distinct().Select(g => new RefreshStudentLoans
                {
                    LiabilityGroupId = g, Capabilities = [CapabilityRefreshStudentLoans.LiabilityGroupPayoffQuote],
                }).ToList() is { Count: > 0 } sl ? sl : null,
        };
        try
        {
            await _client.RealTimeData.RequestLiabilityRefresh(
                new RequestLiabilityRefreshRequest { UserId = userId, Body = body }, NoRetry, ct);
        }
        catch (Exception ex) when (ex is SdkConnectionException || ex is ApiException { StatusCode: >= (HttpStatusCode)400 and < (HttpStatusCode)500 })
        {
            // It may have landed, or be taken: whatever the provider holds for this key is the answer.
            if (await ProbeAsync(userId, extRequestId, ct) != RefreshState.Missing) return;
            if (ex is ApiException a) throw Map(a, "Spinwheel refused the refresh request.");
            throw Transport(ex);
        }
        catch (ApiException ex)
        {
            throw Map(ex);
        }
        catch (SdkException ex)
        {
            throw Transport(ex);
        }
    }

    private async Task<RefreshState> WaitAsync(string userId, string extRequestId, RefreshState state, CancellationToken ct)
    {
        while (state == RefreshState.InProgress)
        {
            await Task.Delay(PollInterval, ct);
            state = await ProbeAsync(userId, extRequestId, ct);
            if (state == RefreshState.Missing) state = RefreshState.InProgress;
        }
        return state;
    }

    private static string Generation(string userId, List<DebtRecord> targets)
    {
        var ids = string.Join(",", targets.Select(t => t.Dto.DebtId).OrderBy(x => x, StringComparer.Ordinal));
        var stamp = targets.Max(t => t.UpdatedOn).ToString("R", CultureInfo.InvariantCulture);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{userId}|{ids}|{stamp}"));
        return Convert.ToHexString(hash)[..32].ToLowerInvariant();
    }

    // ---------------------------------------------------------------- error boundary

    private async Task<T> Guard<T>(Func<Task<T>> call, string notFound, string refusal = "Spinwheel refused the request.")
    {
        try
        {
            return await call();
        }
        catch (ApiException ex)
        {
            throw Map(ex, refusal, notFound);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Spinwheel credentials are missing or were rejected.");
            throw new DebtException(503, "The debt service is temporarily unavailable.");
        }
        catch (SdkException ex)
        {
            throw Transport(ex);
        }
    }

    private DebtException Map(ApiException ex, string refusal = "Spinwheel refused the request.", string? notFound = null)
    {
        _logger.LogWarning("Spinwheel answered {Status} for {Method} {Uri}", (int)ex.StatusCode, ex.Method, ex.RequestUri?.AbsolutePath);
        var code = (int)ex.StatusCode;
        if (code == 404) return new DebtException(404, notFound ?? "Spinwheel does not know that.");
        // 401/403/429 are about our credentials and quota, not the shopper's request.
        if (code is 401 or 403 or 429) return new DebtException(503, "The debt service is temporarily unavailable.");
        if (code is >= 400 and < 500) return new DebtException(422, refusal);
        return new DebtException(503, "The debt service is temporarily unavailable.");
    }

    private DebtException Transport(Exception ex)
    {
        _logger.LogWarning(ex, "Spinwheel did not answer usably");
        return new DebtException(503, "The debt service did not answer in time; try again.");
    }
}
