using System;
using System.Collections.Generic;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints.Spinwheel;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Orchestrates the debt manager's work against Spinwheel: listing a shopper's debts, saving a
/// debt's account details (routing to the right per-type endpoint and host), and resolving which
/// debts can be paid.
/// </summary>
internal class DebtService
{
    private readonly ISpinwheelClient _client;

    private static readonly Regex CardExpiryPattern = new(@"^(0[1-9]|1[0-2])/([0-9]{4})$", RegexOptions.Compiled);

    public DebtService(ISpinwheelClient client) => _client = client;

    /// <summary>Lists the shopper's debts from Spinwheel's cached user profile.</summary>
    public async Task<List<ResolvedLiability>> GetLiabilitiesAsync(string spinwheelUserId, CancellationToken ct)
    {
        var user = await _client.GetUserAsync(spinwheelUserId, ct);
        return DebtMapper.ToResolvedLiabilities(user);
    }

    /// <summary>
    /// Confirms Spinwheel recognises the user ID (used when a shopper links one). Throws
    /// <see cref="SpinwheelException"/> with a 404 when it does not.
    /// </summary>
    public Task EnsureUserExistsAsync(string spinwheelUserId, CancellationToken ct) =>
        _client.GetUserAsync(spinwheelUserId, ct);

    /// <summary>Starts a real-time balance refresh for the given credit cards.</summary>
    public Task StartRefreshAsync(string spinwheelUserId, string extRequestId,
        IEnumerable<string> creditCardIds, CancellationToken ct) =>
        _client.StartRefreshAsync(spinwheelUserId, extRequestId, creditCardIds, ct);

    /// <summary>
    /// Polls a refresh and reports whether every transaction has reached a terminal state
    /// (completed or failed).
    /// </summary>
    public async Task<bool> IsRefreshDoneAsync(string spinwheelUserId, string extRequestId, CancellationToken ct)
    {
        var txns = await _client.GetRefreshStatusAsync(spinwheelUserId, extRequestId, ct);
        if (txns.Count == 0)
            return false;

        foreach (var t in txns)
        {
            var status = t.RefreshTransactionStatus;
            var terminal = string.Equals(status, "COMPLETED", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(status, "FAILED", StringComparison.OrdinalIgnoreCase);
            if (!terminal)
                return false;
        }
        return true;
    }

    /// <summary>
    /// Saves the supplied details for one debt, mapping the details onto the fields its type
    /// supports and calling the right Spinwheel endpoint. Returns an outcome rather than throwing
    /// so a caller handling many debts can keep going when one fails.
    /// </summary>
    public async Task<SaveResult> SaveDetailsAsync(string spinwheelUserId, DebtKind kind, string debtId,
        AccountDetailsInput details, CancellationToken ct)
    {
        if (!details.HasAny)
            return SaveResult.Fail("No account details were supplied.", (int)HttpStatusCode.BadRequest);

        try
        {
            return kind switch
            {
                DebtKind.CreditCard => await SaveCreditCardAsync(spinwheelUserId, debtId, details, ct),
                DebtKind.StudentLoan => await SaveStudentLoanAsync(spinwheelUserId, debtId, details, ct),
                _ => await SaveSimpleLoanAsync(spinwheelUserId, kind, debtId, details, ct)
            };
        }
        catch (SpinwheelException ex)
        {
            // Surface Spinwheel's reason; a 404 means it no longer knows the debt.
            var status = ex.UpstreamStatusCode == (int)HttpStatusCode.NotFound
                ? (int)HttpStatusCode.NotFound
                : (int)HttpStatusCode.BadRequest;
            return SaveResult.Fail(ex.Message, status);
        }
    }

    private async Task<SaveResult> SaveCreditCardAsync(string userId, string debtId, AccountDetailsInput details,
        CancellationToken ct)
    {
        string? month = null, year = null;
        if (!string.IsNullOrWhiteSpace(details.CardExpiry))
        {
            var match = CardExpiryPattern.Match(details.CardExpiry.Trim());
            if (!match.Success)
                return SaveResult.Fail("cardExpiry must be in MM/YYYY format.", (int)HttpStatusCode.BadRequest);
            month = match.Groups[1].Value;
            year = match.Groups[2].Value;
        }

        var hasAccountNumber = !string.IsNullOrWhiteSpace(details.AccountNumber);
        if (!hasAccountNumber && month is null)
            return SaveResult.Fail("A credit card accepts only an account number or a card expiry.",
                (int)HttpStatusCode.BadRequest);

        await _client.PatchCreditCardAsync(userId, debtId,
            hasAccountNumber ? details.AccountNumber : null, month, year, ct);
        return SaveResult.Ok();
    }

    private async Task<SaveResult> SaveStudentLoanAsync(string userId, string debtId, AccountDetailsInput details,
        CancellationToken ct)
    {
        var hasAccountNumber = !string.IsNullOrWhiteSpace(details.AccountNumber);
        SpinwheelAddress? address = null;

        if (details.BillingAddress?.HasAny ?? false)
        {
            var a = details.BillingAddress!;
            if (string.IsNullOrWhiteSpace(a.Line1) || string.IsNullOrWhiteSpace(a.City) ||
                string.IsNullOrWhiteSpace(a.State) || string.IsNullOrWhiteSpace(a.Zip))
            {
                return SaveResult.Fail("A billing address needs line1, city, state and zip.",
                    (int)HttpStatusCode.BadRequest);
            }
            address = new SpinwheelAddress(a.Line1!.Trim(),
                string.IsNullOrWhiteSpace(a.Line2) ? null : a.Line2!.Trim(),
                a.City!.Trim(), a.State!.Trim(), a.Zip!.Trim());
        }

        if (!hasAccountNumber && address is null)
            return SaveResult.Fail("A student loan accepts only an account number or a billing address.",
                (int)HttpStatusCode.BadRequest);

        await _client.PatchStudentLoanAsync(userId, debtId,
            hasAccountNumber ? details.AccountNumber : null, address, ct);
        return SaveResult.Ok();
    }

    private async Task<SaveResult> SaveSimpleLoanAsync(string userId, DebtKind kind, string debtId,
        AccountDetailsInput details, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(details.AccountNumber))
            return SaveResult.Fail($"A {kind.ToApiName()} accepts only an account number.",
                (int)HttpStatusCode.BadRequest);

        await _client.PatchSimpleLoanAsync(userId, kind, debtId, details.AccountNumber!.Trim(), ct);
        return SaveResult.Ok();
    }

    /// <summary>
    /// Asks Spinwheel which of the given debts can be paid. Returns a set of the debt IDs that can.
    /// Debts of a type Spinwheel's payment-rails endpoint does not accept (miscellaneous) are
    /// simply absent from the result and so treated as not payable.
    /// </summary>
    public async Task<HashSet<string>> ResolvePayableAsync(string spinwheelUserId,
        IEnumerable<(DebtKind Kind, string DebtId)> debts, CancellationToken ct)
    {
        var idsByKind = new Dictionary<DebtKind, List<string>>();
        foreach (var (kind, debtId) in debts)
        {
            // Miscellaneous liabilities cannot be submitted for payment-rail resolution.
            if (kind == DebtKind.Other) continue;
            if (!idsByKind.TryGetValue(kind, out var list))
                idsByKind[kind] = list = new List<string>();
            list.Add(debtId);
        }

        var payable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (idsByKind.Count == 0)
            return payable;

        var results = await _client.ResolvePaymentRailsAsync(spinwheelUserId, idsByKind, ct);
        foreach (var r in results)
        {
            if (string.Equals(r.Status, "SUPPORTED", StringComparison.OrdinalIgnoreCase) && r.AnyId is not null)
                payable.Add(r.AnyId);
        }
        return payable;
    }
}
