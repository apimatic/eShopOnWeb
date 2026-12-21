using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using SpinwheelApi;
using SpinwheelApi.Core.Exceptions;
using SpinwheelApi.Errors;
using SpinwheelApi.Models;
using SpinwheelApi.Models.Enums;
using SpinwheelApi.Requests.RealTimeData;
using SpinwheelApi.Requests.UserManagement;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// All calls to Spinwheel for the debt manager. A singleton: it owns the one SDK client and the
/// in-flight refreshes (entries are removed when a refresh ends, so nothing piles up over weeks).
/// </summary>
public class SpinwheelDebtService
{
    public static readonly TimeSpan RefreshWait = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RefreshHardCap = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RecentRefreshTtl = TimeSpan.FromSeconds(30);

    private enum Kind { CreditCard, StudentLoan, AutoLoan, HomeLoan, PersonalLoan, Other }

    private sealed class DebtInfo
    {
        public Kind Kind;
        public string Id = "";
        public double Balance;
        public bool CanBePaid;
        public List<string> Missing = new();
        public bool RealtimeBalance;
        public bool PayoffSummary;
        public bool GroupQuote;
        public string? LiabilityGroupId;

        public string TypeName => Kind switch
        {
            Kind.CreditCard => "creditCard",
            Kind.StudentLoan => "studentLoan",
            Kind.AutoLoan => "autoLoan",
            Kind.HomeLoan => "homeLoan",
            Kind.PersonalLoan => "personalLoan",
            _ => "other",
        };

        public DebtDto ToDto() => new()
        {
            DebtId = Id,
            Type = TypeName,
            Balance = Math.Round(Balance, 2),
            CanBePaid = CanBePaid,
            Missing = Missing.ToList(),
        };
    }

    private sealed record RefreshOutcome(List<DebtDto>? Debts, DebtApiException? Error);

    private readonly SpinwheelApiClient _client;
    private readonly IMemoryCache _cache;
    private readonly ILogger<SpinwheelDebtService> _logger;
    private readonly object _gate = new();
    private readonly Dictionary<string, TaskCompletionSource<RefreshOutcome>> _inFlight = new();

    public SpinwheelDebtService(SpinwheelApiClient client, IMemoryCache cache, ILogger<SpinwheelDebtService> logger)
    {
        _client = client;
        _cache = cache;
        _logger = logger;
    }

    // ---------------------------------------------------------------- feature 1

    public async Task<List<DebtDto>> GetDebtsAsync(string userId, CancellationToken ct) =>
        (await LoadDebtsAsync(userId, ct)).Select(d => d.ToDto()).ToList();

    /// <summary>Used when linking: succeeds only for a Spinwheel user this key can read.</summary>
    public async Task EnsureUserExistsAsync(string userId, CancellationToken ct) => await LoadDebtsAsync(userId, ct);

    private async Task<List<DebtInfo>> LoadDebtsAsync(string userId, CancellationToken ct)
    {
        UserProfileResponse response;
        try
        {
            var result = await _client.UserManagement.GetUserAsResult(new GetUserRequest { UserId = userId }, cancellationToken: ct);
            if (result.StatusCode == System.Net.HttpStatusCode.PartialContent)
            {
                _logger.LogWarning("Spinwheel returned a partial profile (206) for user {UserId}", userId);
                throw new DebtApiException(409, "Spinwheel only holds a partial profile for this user right now, so the list of debts would be incomplete. Try again later.");
            }
            response = result.GetResponseOrThrow();
        }
        catch (Exception ex) when (ex is not DebtApiException && ex is not OperationCanceledException)
        {
            throw Translate(ex, "reading the debts");
        }

        var p = response.Data;
        var debts = new List<DebtInfo>();
        foreach (var c in p.CreditCards ?? [])
            debts.Add(Build(Kind.CreditCard, c.CreditCardId, c.BalanceDetails?.OutstandingBalance, c.Capabilities));
        foreach (var l in p.StudentLoans ?? [])
            debts.Add(Build(Kind.StudentLoan, l.StudentLoanId, l.BalanceDetails?.OutstandingBalance, l.Capabilities));
        foreach (var l in p.AutoLoans ?? [])
            debts.Add(Build(Kind.AutoLoan, l.AutoLoanId, l.BalanceDetails?.OutstandingBalance, l.Capabilities));
        foreach (var l in p.HomeLoans ?? [])
            debts.Add(Build(Kind.HomeLoan, l.HomeLoanId, l.BalanceDetails?.OutstandingBalance, l.Capabilities));
        foreach (var l in p.PersonalLoans ?? [])
            debts.Add(Build(Kind.PersonalLoan, l.PersonalLoanId, l.BalanceDetails?.OutstandingBalance, l.Capabilities));
        foreach (var l in p.MiscellaneousLiabilities ?? [])
            debts.Add(Build(Kind.Other, l.MiscellaneousLiabilityId, l.BalanceDetails?.OutstandingBalance, l.Capabilities));
        return debts;
    }

    private DebtInfo Build(Kind kind, string id, double? balance, CapabilityMatrix? caps)
    {
        var info = new DebtInfo { Kind = kind, Id = id, Balance = balance ?? 0 };
        var bill = caps?.Payments?.BillPayment;
        if (bill is not null)
        {
            info.CanBePaid = bill.Availability == Availability.Supported;
            if (!info.CanBePaid)
            {
                var missing = new HashSet<string>();
                if (bill.Availability == Availability.FieldError)
                {
                    foreach (var fe in bill.FieldErrors ?? [])
                    {
                        var name = Classify(fe.Field);
                        if (name is null)
                            _logger.LogWarning("Unrecognised Spinwheel missing-detail name {Field} on debt {DebtId}", fe.Field, id);
                        else missing.Add(name);
                    }
                }
                if (bill.Description == Description.AccountNumberVerificationFailed)
                    missing.Add("accountNumber");
                info.Missing = new[] { "accountNumber", "billingAddress", "cardExpiry" }.Where(missing.Contains).ToList();
            }
        }
        var data = caps?.Data;
        info.RealtimeBalance = data?.RealtimeBalance?.Availability == Availability.Supported;
        info.PayoffSummary = data?.PayoffSummary?.Availability == Availability.Supported;
        info.GroupQuote = data?.LiabilityGroupPayoffQuote?.Availability == Availability.Supported;
        info.LiabilityGroupId = data?.LiabilityGroupPayoffQuote?.LiabilityGroupId;
        return info;
    }

    private static string? Classify(string field)
    {
        var f = field.ToUpperInvariant();
        if (f.Contains("EXPIR")) return "cardExpiry";
        if (f.Contains("ADDRESS")) return "billingAddress";
        if (f.Contains("ACCOUNT") || f.Contains("CARD_NUMBER")) return "accountNumber";
        return null;
    }

    // ---------------------------------------------------------------- features 2 and 3

    public async Task SaveDetailsAsync(string userId, string debtId, DebtDetailsDto details, CancellationToken ct)
    {
        var debts = await LoadDebtsAsync(userId, ct);
        var matches = debts.Where(d => d.Id == debtId).ToList();
        if (matches.Count == 0)
            throw new DebtApiException(404, $"Spinwheel does not know a debt with id '{debtId}' for this shopper.");
        if (matches.Count > 1)
            throw new DebtApiException(409, $"The debt id '{debtId}' is ambiguous.");
        await SaveAsync(userId, matches[0], details, ct);
    }

    public async Task<List<PayableResultDto>> MakePayableAsync(string userId, IReadOnlyList<PayableDebtDto> items, CancellationToken ct)
    {
        var debts = await LoadDebtsAsync(userId, ct);
        var results = new List<PayableResultDto>();
        var saved = new Dictionary<string, PayableDebtDto>();
        foreach (var item in items)
        {
            var r = new PayableResultDto { DebtId = item.DebtId };
            results.Add(r);
            var matches = debts.Where(d => d.Id == item.DebtId).ToList();
            if (string.IsNullOrWhiteSpace(item.DebtId) || matches.Count == 0)
            {
                r.Reason = "Spinwheel does not know this debt for this shopper.";
                continue;
            }
            if (matches.Count > 1) { r.Reason = "The debt id is ambiguous."; continue; }
            if (saved.TryGetValue(item.DebtId!, out var earlier))
            {
                if (Same(earlier, item)) { r.Saved = true; continue; }
                r.Reason = "The same debt was sent twice with different details.";
                continue;
            }
            try
            {
                await SaveAsync(userId, matches[0], item, ct);
                r.Saved = true;
                saved[item.DebtId!] = item;
            }
            catch (DebtApiException ex)
            {
                r.Reason = ex.Message;
            }
        }

        // ask Spinwheel again which debts can now be paid
        var fresh = await LoadDebtsAsync(userId, ct);
        foreach (var r in results)
            r.CanBePaid = fresh.FirstOrDefault(d => d.Id == r.DebtId)?.CanBePaid ?? false;
        return results;
    }

    private static bool Same(DebtDetailsDto a, DebtDetailsDto b) =>
        a.AccountNumber == b.AccountNumber && a.CardExpiry == b.CardExpiry
        && a.BillingAddress?.Line1 == b.BillingAddress?.Line1 && a.BillingAddress?.Line2 == b.BillingAddress?.Line2
        && a.BillingAddress?.City == b.BillingAddress?.City && a.BillingAddress?.State == b.BillingAddress?.State
        && a.BillingAddress?.Zip == b.BillingAddress?.Zip;

    private static readonly Regex ExpiryPattern = new(@"^(0[1-9]|1[0-2])/([0-9]{4})$", RegexOptions.Compiled);
    private static readonly Regex DigitsPattern = new(@"^[0-9]+$", RegexOptions.Compiled);

    private async Task SaveAsync(string userId, DebtInfo debt, DebtDetailsDto d, CancellationToken ct)
    {
        if (d.IsEmpty)
            throw new DebtApiException(400, "Send at least one of accountNumber, billingAddress or cardExpiry.");

        var account = string.IsNullOrWhiteSpace(d.AccountNumber) ? null : d.AccountNumber.Trim();
        if (d.AccountNumber is not null && account is null)
            throw new DebtApiException(400, "accountNumber must not be blank.");
        var hasExpiry = !string.IsNullOrWhiteSpace(d.CardExpiry);
        var hasAddress = d.BillingAddress is not null;

        switch (debt.Kind)
        {
            case Kind.CreditCard:
                if (hasAddress) throw new DebtApiException(400, "A billing address cannot be saved for a credit card.");
                break;
            case Kind.StudentLoan:
                if (hasExpiry) throw new DebtApiException(400, "A card expiry cannot be saved for a student loan.");
                break;
            default:
                if (hasAddress) throw new DebtApiException(400, $"A billing address cannot be saved for this kind of debt ({debt.TypeName}).");
                if (hasExpiry) throw new DebtApiException(400, $"A card expiry cannot be saved for this kind of debt ({debt.TypeName}).");
                break;
        }
        if (account is not null && debt.Kind == Kind.CreditCard && (!DigitsPattern.IsMatch(account) || account.Length < 6))
            throw new DebtApiException(400, "accountNumber must be digits only, at least 6 long.");

        try
        {
            switch (debt.Kind)
            {
                case Kind.CreditCard:
                {
                    var profile = new UpdateCreditCardProfile { AccountNumber = account };
                    if (hasExpiry)
                    {
                        var m = ExpiryPattern.Match(d.CardExpiry!.Trim());
                        if (!m.Success) throw new DebtApiException(400, "cardExpiry must look like MM/YYYY.");
                        profile = profile with { ExpirationDate = new UpdateCreditCardExpirationDate { Month = m.Groups[1].Value, Year = m.Groups[2].Value } };
                    }
                    var req = new UpdateCreditCardOperationRequest
                    {
                        UserId = userId,
                        CreditCardId = debt.Id,
                        Body = new UpdateCreditCardRequest { CardProfile = profile },
                    };
                    await WithResend(() => _client.UserManagement.UpdateCreditCard(req, cancellationToken: ct));
                    break;
                }
                case Kind.StudentLoan:
                {
                    var body = new UpdateStudentLoanRequest { AccountNumber = account };
                    if (hasAddress) body = body with { Creditor = new CreditorBillingAddress { BillingAddress = ToAddress(d.BillingAddress!) } };
                    var req = new UpdateStudentLoanOperationRequest { UserId = userId, StudentLoanId = debt.Id, Body = body };
                    await WithResend(() => _client.UserManagement.UpdateStudentLoan(req, cancellationToken: ct));
                    break;
                }
                default:
                {
                    if (account is null) throw new DebtApiException(400, "accountNumber is required for this kind of debt.");
                    var body = new UpdateLiabilityRequest { LiabilityProfile = new LiabilityProfileRequest { AccountNumber = account } };
                    switch (debt.Kind)
                    {
                        case Kind.AutoLoan:
                            await WithResend(() => _client.UserManagement.UpdateAutoLoan(new UpdateAutoLoanRequest { UserId = userId, AutoLoanId = debt.Id, Body = body }, cancellationToken: ct));
                            break;
                        case Kind.HomeLoan:
                            await WithResend(() => _client.UserManagement.UpdateHomeLoan(new UpdateHomeLoanRequest { UserId = userId, HomeLoanId = debt.Id, Body = body }, cancellationToken: ct));
                            break;
                        case Kind.PersonalLoan:
                            await WithResend(() => _client.UserManagement.UpdatePersonalLoan(new UpdatePersonalLoanRequest { UserId = userId, PersonalLoanId = debt.Id, Body = body }, cancellationToken: ct));
                            break;
                        default:
                            await WithResend(() => _client.UserManagement.UpdateMiscellaneousLiability(new UpdateMiscellaneousLiabilityRequest { UserId = userId, MiscellaneousLiabilityId = debt.Id, Body = body }, cancellationToken: ct));
                            break;
                    }
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is not DebtApiException && ex is not OperationCanceledException)
        {
            throw Translate(ex, "saving the details");
        }
    }

    private static Address ToAddress(BillingAddressDto a)
    {
        string Need(string? v, string name) =>
            string.IsNullOrWhiteSpace(v) ? throw new DebtApiException(400, $"billingAddress.{name} is required.") : v.Trim();
        var zip = Need(a.Zip, "zip");
        if (zip.Length != 5 || !DigitsPattern.IsMatch(zip)) throw new DebtApiException(400, "billingAddress.zip must be 5 digits.");
        var stateText = Need(a.State, "state").ToUpperInvariant();
        if (!SpinwheelApi.Models.Enums.State.TryGetKnownValue(stateText, out var state) || state is null)
            throw new DebtApiException(400, "billingAddress.state must be a two-letter US state code.");
        var line1 = Need(a.Line1, "line1");
        var city = Need(a.City, "city");
        if (line1.Length > 50 || city.Length > 50 || (a.Line2?.Length ?? 0) > 50)
            throw new DebtApiException(400, "billingAddress lines and city are at most 50 characters.");
        return new Address
        {
            AddressLine1 = line1,
            AddressLine2 = string.IsNullOrWhiteSpace(a.Line2) ? null : a.Line2.Trim(),
            City = city,
            State = state,
            Zip = zip,
        };
    }

    /// <summary>
    /// Details are set-to-value, so after a dropped connection (outcome unknown) sending the same
    /// value once more is safe and settles it; a real refusal is never repeated.
    /// </summary>
    private static async Task WithResend(Func<Task> write)
    {
        try { await Once(write); }
        catch (SdkConnectionException) { await Once(write); }
    }

    // Nothing in the answer to a save is read: a 2xx whose body does not match the model still means "saved".
    private static async Task Once(Func<Task> write)
    {
        try { await write(); }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode is >= 200 and < 300) { }
    }

    // ---------------------------------------------------------------- feature 4

    public async Task<List<DebtDto>> RefreshAsync(string userId, CancellationToken ct)
    {
        if (_cache.TryGetValue(RecentKey(userId), out List<DebtDto>? recent) && recent is not null)
            return recent;

        TaskCompletionSource<RefreshOutcome> tcs;
        bool starter = false;
        lock (_gate)
        {
            if (!_inFlight.TryGetValue(userId, out tcs!))
            {
                tcs = new TaskCompletionSource<RefreshOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
                _inFlight[userId] = tcs;
                starter = true;
            }
        }
        if (starter) _ = RunRefreshAsync(userId, tcs);

        RefreshOutcome outcome;
        try
        {
            outcome = await tcs.Task.WaitAsync(RefreshWait, ct);
        }
        catch (TimeoutException)
        {
            throw new DebtApiException(409, "The refresh is still running. Ask again shortly; the same refresh will be picked up.");
        }
        if (outcome.Error is not null) throw outcome.Error;
        return outcome.Debts!;
    }

    private static string RecentKey(string userId) => "spinwheel-refresh-done:" + userId;

    private async Task RunRefreshAsync(string userId, TaskCompletionSource<RefreshOutcome> tcs)
    {
        RefreshOutcome outcome;
        try
        {
            using var cts = new CancellationTokenSource(RefreshHardCap);
            var debts = await RefreshCoreAsync(userId, cts.Token);
            _cache.Set(RecentKey(userId), debts, RecentRefreshTtl);
            outcome = new RefreshOutcome(debts, null);
        }
        catch (DebtApiException ex)
        {
            outcome = new RefreshOutcome(null, ex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected failure refreshing balances for Spinwheel user {UserId}", userId);
            outcome = new RefreshOutcome(null, new DebtApiException(502, "The refresh could not be completed."));
        }
        finally
        {
            lock (_gate) { _inFlight.Remove(userId); }
        }
        tcs.TrySetResult(outcome);
    }

    private async Task<List<DebtDto>> RefreshCoreAsync(string userId, CancellationToken ct)
    {
        var debts = await LoadDebtsAsync(userId, ct);

        var cards = debts.Where(d => d.Kind == Kind.CreditCard && d.RealtimeBalance)
            .Select(d => new RefreshCreditCards { Id = d.Id, Capabilities = [CapabilityRefreshCreditCards.RealtimeBalance] }).ToList();
        var autos = debts.Where(d => d.Kind == Kind.AutoLoan && d.PayoffSummary)
            .Select(d => new RefreshAutoLoans { Id = d.Id, Capabilities = [CapabilityRefreshAutoLoans.PayoffSummary] }).ToList();
        var students = debts.Where(d => d.Kind == Kind.StudentLoan && d.GroupQuote && d.LiabilityGroupId is not null)
            .Select(d => d.LiabilityGroupId!).Distinct()
            .Select(g => new RefreshStudentLoans { LiabilityGroupId = g, Capabilities = [CapabilityRefreshStudentLoans.LiabilityGroupPayoffQuote] }).ToList();

        if (cards.Count + autos.Count + students.Count == 0)
            throw new DebtApiException(409, "None of the debts supports a balance refresh, so there is nothing to refresh.");

        var extRequestId = Guid.NewGuid().ToString("N");
        var body = new RefreshLiabilitiesRequest
        {
            ExtRequestId = extRequestId,
            CreditCards = cards.Count > 0 ? cards : null,
            AutoLoans = autos.Count > 0 ? autos : null,
            StudentLoans = students.Count > 0 ? students : null,
        };

        try
        {
            try
            {
                await Once(() => _client.RealTimeData.RequestLiabilityRefresh(new RequestLiabilityRefreshRequest { UserId = userId, Body = body }, cancellationToken: ct));
            }
            catch (SdkConnectionException)
            {
                // Unknown outcome: the provider's record for this id settles it.
                await _client.RealTimeData.GetRefreshStatus(new GetRefreshStatusRequest { UserId = userId, ExtRequestId = extRequestId }, cancellationToken: ct);
            }
        }
        catch (Exception ex) when (ex is not DebtApiException && ex is not OperationCanceledException)
        {
            throw Translate(ex, "starting the refresh");
        }

        var delay = TimeSpan.FromSeconds(2);
        while (true)
        {
            RefreshLiabilitiesResponse status;
            try
            {
                status = await _client.RealTimeData.GetRefreshStatus(new GetRefreshStatusRequest { UserId = userId, ExtRequestId = extRequestId }, cancellationToken: ct);
            }
            catch (Exception ex) when (ex is not DebtApiException && ex is not OperationCanceledException)
            {
                throw Translate(ex, "checking the refresh");
            }

            var rows = status.Data ?? [];
            if (!rows.Any(r => r.RefreshTransactionStatus == RefreshTransactionStatus.InProgress))
            {
                if (rows.Count > 0 && rows.All(r => r.RefreshTransactionStatus == RefreshTransactionStatus.Failed))
                    throw new DebtApiException(409, "The refresh failed for every debt; the earlier balances are unchanged.");
                break;
            }
            try { await Task.Delay(delay, ct); }
            catch (OperationCanceledException)
            {
                throw new DebtApiException(409, "The refresh is still running.");
            }
            if (delay < TimeSpan.FromSeconds(5)) delay += TimeSpan.FromSeconds(1);
        }

        return await GetDebtsAsync(userId, ct);
    }

    // ---------------------------------------------------------------- errors

    private DebtApiException Translate(Exception ex, string what)
    {
        switch (ex)
        {
            case ResponseDeserializationException:
                _logger.LogWarning(ex, "Unreadable Spinwheel response while {What}", what);
                return new DebtApiException(502, "The debt service returned a response that could not be processed.", ex);
            case ApiException api:
            {
                var status = (int)api.StatusCode;
                _logger.LogWarning("Spinwheel answered {Status} while {What}", status, what);
                if (status == 400)
                    return new DebtApiException(400, "Spinwheel rejected the request" + (DescOf(api) is { } d ? $": {d}" : "."), ex);
                if (status == 404)
                    return new DebtApiException(404, "Spinwheel does not know that user or debt.", ex);
                if (status == 429)
                    return new DebtApiException(503, "Spinwheel is busy. Try again shortly.", ex);
                if (status is 401 or 403 || status >= 500)
                    return new DebtApiException(502, "The debt service is unavailable right now.", ex);
                return new DebtApiException(409, $"Spinwheel could not carry out the request (status {status}).", ex);
            }
            case SdkTimeoutException:
                _logger.LogWarning("Spinwheel timed out while {What}", what);
                return new DebtApiException(504, "The debt service did not answer in time.", ex);
            default:
                _logger.LogWarning(ex, "Spinwheel call failed while {What}", what);
                return new DebtApiException(502, "The debt service is unavailable right now.", ex);
        }
    }

    private static string? DescOf(ApiException ex)
    {
        BadRequestResponse? b = null;
        _ = ex switch
        {
            ApiException<GetUserError> e => e.Error.TryGetBadRequestResponse(out b),
            ApiException<UpdateCreditCardError> e => e.Error.TryGetBadRequestResponse(out b),
            ApiException<UpdateStudentLoanError> e => e.Error.TryGetBadRequestResponse(out b),
            ApiException<UpdateAutoLoanError> e => e.Error.TryGetBadRequestResponse(out b),
            ApiException<UpdateHomeLoanError> e => e.Error.TryGetBadRequestResponse(out b),
            ApiException<UpdatePersonalLoanError> e => e.Error.TryGetBadRequestResponse(out b),
            ApiException<UpdateMiscellaneousLiabilityError> e => e.Error.TryGetBadRequestResponse(out b),
            _ => false,
        };
        return b?.Status.Desc;
    }
}
