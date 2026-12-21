using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.DebtManagerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Specifications;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints;
using Microsoft.Extensions.Logging;
using SpinwheelApi.Models;
using SpinwheelApi.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.DebtManager;

/// <summary>
/// The debt manager: links a shopper to their Spinwheel user and works on that user's debts only.
/// Every failure leaves as a <see cref="DebtManagerException"/> (a 4xx with a reason).
/// </summary>
public class DebtManagerService
{
    /// <summary>How long a refresh request waits for Spinwheel's data to be ready (task requirement).</summary>
    public static readonly TimeSpan RefreshWindow = TimeSpan.FromSeconds(60);

    /// <summary>How often a running refresh is polled.</summary>
    public static readonly TimeSpan RefreshPollInterval = TimeSpan.FromSeconds(3);

    /// <summary>Most debts one make-payable request may carry, so the request stays within a bounded time.</summary>
    public const int MaxDebtsPerPayableRequest = 25;

    private readonly IRepository<SpinwheelLink> _links;
    private readonly SpinwheelGateway _spinwheel;
    private readonly KeyedLocks _locks;
    private readonly TimeProvider _time;
    private readonly ILogger<DebtManagerService> _logger;

    public DebtManagerService(IRepository<SpinwheelLink> links, SpinwheelGateway spinwheel, KeyedLocks locks,
        TimeProvider time, ILogger<DebtManagerService> logger)
    {
        _links = links;
        _spinwheel = spinwheel;
        _locks = locks;
        _time = time;
        _logger = logger;
    }

    // ---------------------------------------------------------------- link

    public async Task<string> LinkAsync(string buyerId, string? userId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId) || !Guid.TryParse(userId.Trim(), out var parsed))
        {
            throw new DebtManagerException(StatusCodes.Status400BadRequest,
                "userId must be a Spinwheel user ID (a UUID).");
        }
        var spinwheelUserId = parsed.ToString("D");

        using var turn = await _locks.AcquireAsync("link:" + buyerId, cancellationToken);

        var existing = await _links.FirstOrDefaultAsync(new SpinwheelLinkByBuyerSpecification(buyerId), cancellationToken);
        if (existing is not null)
        {
            if (existing.SpinwheelUserId == spinwheelUserId)
            {
                return spinwheelUserId; // already linked: a repeat of the same request
            }
            throw new DebtManagerException(StatusCodes.Status409Conflict,
                "This shopper is already linked to a different Spinwheel user.");
        }

        if (await _links.AnyAsync(new SpinwheelLinkByUserIdSpecification(spinwheelUserId), cancellationToken))
        {
            throw new DebtManagerException(StatusCodes.Status409Conflict,
                "That Spinwheel user is already linked to another shopper.");
        }

        UserProfile profile;
        try
        {
            profile = await _spinwheel.GetUserAsync(spinwheelUserId, cancellationToken);
        }
        catch (SpinwheelFailure failure) when (failure.Kind == SpinwheelFailureKind.NotFound)
        {
            throw new DebtManagerException(StatusCodes.Status404NotFound,
                "Spinwheel has no user with that ID.", failure);
        }
        catch (SpinwheelFailure failure)
        {
            throw DebtManagerException.From(failure);
        }

        if (!string.Equals(profile.UserId, spinwheelUserId, StringComparison.OrdinalIgnoreCase))
        {
            throw new DebtManagerException(StatusCodes.Status404NotFound, "Spinwheel has no user with that ID.");
        }

        try
        {
            await _links.AddAsync(new SpinwheelLink(buyerId, spinwheelUserId, _time.GetUtcNow()), CancellationToken.None);
        }
        catch (DbUpdateException ex)
        {
            // Another instance linked at the same moment: settle against what the database now holds.
            var winner = await _links.FirstOrDefaultAsync(new SpinwheelLinkByBuyerSpecification(buyerId), CancellationToken.None);
            if (winner?.SpinwheelUserId == spinwheelUserId)
            {
                return spinwheelUserId;
            }
            throw new DebtManagerException(StatusCodes.Status409Conflict,
                "That Spinwheel user or this shopper was linked by another request.", ex);
        }

        _logger.LogInformation("Shopper {BuyerId} linked Spinwheel user {SpinwheelUserId}.", buyerId, spinwheelUserId);
        return spinwheelUserId;
    }

    // ---------------------------------------------------------------- feature 1: debts

    public async Task<IReadOnlyList<DebtView>> GetDebtsAsync(string buyerId, CancellationToken cancellationToken)
    {
        var link = await RequireLinkAsync(buyerId, cancellationToken);
        return await ReadDebtsAsync(link.SpinwheelUserId, cancellationToken);
    }

    // ---------------------------------------------------------------- feature 2: account details

    public async Task<DebtView?> SaveDetailsAsync(string buyerId, string debtId, DebtDetailsInput? input,
        CancellationToken cancellationToken)
    {
        var parsed = DebtDetailsValidator.Parse(input);
        if (parsed.Details is null)
        {
            throw new DebtManagerException(StatusCodes.Status400BadRequest, parsed.Error!);
        }

        var link = await RequireLinkAsync(buyerId, cancellationToken);
        var debts = await ReadDebtsAsync(link.SpinwheelUserId, cancellationToken);
        var debt = FindDebt(debts, debtId) ?? throw new DebtManagerException(StatusCodes.Status404NotFound,
            $"Spinwheel does not know a debt {debtId} for this shopper.");

        if (DebtDetailsValidator.CheckFitsDebt(parsed.Details, debt.Kind) is { } misfit)
        {
            throw new DebtManagerException(StatusCodes.Status400BadRequest, misfit);
        }

        try
        {
            await SaveConvergedAsync(link.SpinwheelUserId, debt, parsed.Details, cancellationToken);
        }
        catch (SpinwheelFailure failure) when (failure.Kind == SpinwheelFailureKind.NotFound)
        {
            throw new DebtManagerException(StatusCodes.Status404NotFound,
                $"Spinwheel does not know a debt {debtId} for this shopper.", failure);
        }
        catch (SpinwheelFailure failure)
        {
            throw DebtManagerException.From(failure);
        }

        // Read the debt back so the shopper sees what Spinwheel now says about it. The save itself is done,
        // so a failed read-back does not turn the answer into a failure.
        try
        {
            return FindDebt(await ReadDebtsAsync(link.SpinwheelUserId, cancellationToken), debtId);
        }
        catch (DebtManagerException ex)
        {
            _logger.LogWarning("Debt {DebtId} saved, but reading it back failed: {Reason}", debtId, ex.Reason);
            return null;
        }
    }

    // ---------------------------------------------------------------- feature 3: make debts payable

    public async Task<IReadOnlyList<PayableResult>> MakePayableAsync(string buyerId,
        IReadOnlyList<PayableDebtInput>? items, CancellationToken cancellationToken)
    {
        if (items is null || items.Count == 0)
        {
            throw new DebtManagerException(StatusCodes.Status400BadRequest,
                "Send the debts to make payable, each with its debtId and details.");
        }
        if (items.Count > MaxDebtsPerPayableRequest)
        {
            throw new DebtManagerException(StatusCodes.Status400BadRequest,
                $"Send at most {MaxDebtsPerPayableRequest} debts per request.");
        }

        var link = await RequireLinkAsync(buyerId, cancellationToken);
        var debts = await ReadDebtsAsync(link.SpinwheelUserId, cancellationToken);

        var outcomes = new List<(string DebtId, bool Saved, string? Reason)>();
        foreach (var item in items)
        {
            var debtId = item?.DebtId?.Trim() ?? string.Empty;
            outcomes.Add(await SaveOneAsync(link.SpinwheelUserId, debts, debtId, item, cancellationToken));
        }

        IReadOnlyList<DebtView> after;
        try
        {
            after = await ReadDebtsAsync(link.SpinwheelUserId, cancellationToken);
        }
        catch (DebtManagerException ex)
        {
            throw new DebtManagerException(ex.StatusCode,
                "The details were sent, but Spinwheel could not say which debts can now be paid. "
                + "Sending the same request again is safe.", ex);
        }

        return outcomes
            .Select(o => new PayableResult(o.DebtId, o.Saved, o.Reason, FindDebt(after, o.DebtId)?.CanBePaid ?? false))
            .ToList();
    }

    private async Task<(string DebtId, bool Saved, string? Reason)> SaveOneAsync(string spinwheelUserId,
        IReadOnlyList<DebtView> debts, string debtId, PayableDebtInput? item, CancellationToken cancellationToken)
    {
        if (debtId.Length == 0)
        {
            return (debtId, false, "debtId is required.");
        }
        var parsed = DebtDetailsValidator.Parse(item);
        if (parsed.Details is null)
        {
            return (debtId, false, parsed.Error);
        }
        var debt = FindDebt(debts, debtId);
        if (debt is null)
        {
            return (debtId, false, $"Spinwheel does not know a debt {debtId} for this shopper.");
        }
        if (DebtDetailsValidator.CheckFitsDebt(parsed.Details, debt.Kind) is { } misfit)
        {
            return (debtId, false, misfit);
        }

        try
        {
            await SaveConvergedAsync(spinwheelUserId, debt, parsed.Details, cancellationToken);
            return (debtId, true, null);
        }
        catch (SpinwheelFailure failure)
        {
            var reason = failure.Kind == SpinwheelFailureKind.NotFound
                ? $"Spinwheel does not know a debt {debtId} for this shopper."
                : DebtManagerException.From(failure).Reason;
            return (debtId, false, reason);
        }
    }

    /// <summary>
    /// Saves details on one debt so that a repeat, a race or a dropped call converges on one result.
    /// The update takes no idempotency key, but it overwrites: sending the same values again is harmless.
    /// Order: callers of one debt take turns → write → on an unknown outcome, look at what Spinwheel holds
    /// → if it cannot be confirmed, write the same values again → look again. The error stands only when
    /// nothing confirms it.
    /// </summary>
    private async Task SaveConvergedAsync(string spinwheelUserId, DebtView debt, DebtDetails details,
        CancellationToken cancellationToken)
    {
        using var turn = await _locks.AcquireAsync($"details:{spinwheelUserId}:{debt.DebtId}", cancellationToken);

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await WriteDetailsAsync(spinwheelUserId, debt, details);
                _logger.LogInformation("Saved {Fields} on {Kind} debt {DebtId} of Spinwheel user {SpinwheelUserId}.",
                    string.Join(",", details.FieldNames()), debt.Kind, debt.DebtId, spinwheelUserId);
                return;
            }
            catch (SpinwheelFailure failure) when (failure.Kind == SpinwheelFailureKind.UnknownOutcome)
            {
                if (await ConfirmedAsync(spinwheelUserId, debt.DebtId, details))
                {
                    _logger.LogInformation("Save on debt {DebtId} had an unknown outcome; Spinwheel shows it landed.", debt.DebtId);
                    return;
                }
                if (attempt >= 2)
                {
                    throw;
                }
                _logger.LogWarning("Save on debt {DebtId} had an unknown outcome; sending the same values again.", debt.DebtId);
            }
        }
    }

    private Task WriteDetailsAsync(string spinwheelUserId, DebtView debt, DebtDetails details) => debt.Kind switch
    {
        DebtKind.CreditCard => _spinwheel.UpdateCreditCardAsync(spinwheelUserId, debt.DebtId,
            details.AccountNumber, details.CardExpiry),
        DebtKind.StudentLoan => _spinwheel.UpdateStudentLoanAsync(spinwheelUserId, debt.DebtId,
            details.AccountNumber, details.BillingAddress),
        _ => _spinwheel.UpdateLoanAccountNumberAsync(debt.Kind, spinwheelUserId, debt.DebtId, details.AccountNumber!),
    };

    /// <summary>Whether Spinwheel's record shows every detail sent. A card expiry is never shown, so it never confirms.</summary>
    private async Task<bool> ConfirmedAsync(string spinwheelUserId, string debtId, DebtDetails details)
    {
        if (details.CardExpiry is not null)
        {
            return false;
        }
        try
        {
            var debt = FindDebt(await ReadDebtsAsync(spinwheelUserId, CancellationToken.None), debtId);
            if (debt is null) return false;
            var numberShown = details.AccountNumber is null
                || (details.AccountNumber.Length >= 4 && debt.AccountNumberLastFour == details.AccountNumber[^4..]);
            var addressShown = details.BillingAddress is null
                || (string.Equals(debt.BillingLine1, details.BillingAddress.Line1, StringComparison.OrdinalIgnoreCase)
                    && debt.BillingZip == details.BillingAddress.Zip);
            return numberShown && addressShown;
        }
        catch (DebtManagerException)
        {
            return false;
        }
    }

    // ---------------------------------------------------------------- feature 4: refresh balances

    public async Task<IReadOnlyList<DebtView>> RefreshBalancesAsync(string buyerId, CancellationToken cancellationToken)
    {
        var deadline = _time.GetUtcNow() + RefreshWindow;

        string spinwheelUserId;
        string extRequestId;
        using (await _locks.AcquireAsync("refresh:" + buyerId, cancellationToken))
        {
            var link = await RequireLinkAsync(buyerId, cancellationToken);
            spinwheelUserId = link.SpinwheelUserId;

            var started = await FindOrStartRefreshAsync(link, cancellationToken);
            if (started.AnswerNow is { } debtsNow)
            {
                return debtsNow;
            }
            extRequestId = started.ExtRequestId!;
        }

        // Waiting happens outside the turn, so a re-sent request joins the same refresh instead of queueing.
        var transactions = await WaitForRefreshAsync(spinwheelUserId, extRequestId, deadline, cancellationToken);

        await SettleRefreshAsync(buyerId, extRequestId);

        if (!transactions.Any(t => t.RefreshTransactionStatus == RefreshTransactionStatus.Completed))
        {
            throw new DebtManagerException(StatusCodes.Status424FailedDependency,
                "Spinwheel could not refresh any balance this time. The balances shown before are unchanged.");
        }

        _logger.LogInformation("Balance refresh {ExtRequestId} for Spinwheel user {SpinwheelUserId} finished: {Statuses}.",
            extRequestId, spinwheelUserId,
            string.Join(", ", transactions.Select(t => $"{t.RefreshTransactionId}={t.RefreshTransactionStatus}")));
        return await ReadDebtsAsync(spinwheelUserId, cancellationToken);
    }

    private sealed record RefreshStart(string? ExtRequestId, IReadOnlyList<DebtView>? AnswerNow);

    /// <summary>
    /// Finds the shopper's refresh by its key (the extRequestId stored on the link) or starts one.
    /// The stored id is never trusted on its own: it is always checked against Spinwheel.
    /// </summary>
    private async Task<RefreshStart> FindOrStartRefreshAsync(SpinwheelLink link, CancellationToken cancellationToken)
    {
        if (link.PendingRefreshId is { } pending)
        {
            if (await FindRefreshAsync(link.SpinwheelUserId, pending, cancellationToken))
            {
                _logger.LogInformation("Resuming balance refresh {ExtRequestId} for shopper {BuyerId}.", pending, link.BuyerId);
                return new RefreshStart(pending, null);
            }

            // The refresh never reached Spinwheel: send it again under the same key.
            var debtsForRetry = await ReadDebtsAsync(link.SpinwheelUserId, cancellationToken);
            var retryCards = RefreshableCards(debtsForRetry);
            if (retryCards.Count == 0)
            {
                await ClearRefreshAsync(link);
                return new RefreshStart(null, NothingToRefresh(debtsForRetry));
            }
            await SendRefreshAsync(link, pending, retryCards, cancellationToken);
            return new RefreshStart(pending, null);
        }

        var debts = await ReadDebtsAsync(link.SpinwheelUserId, cancellationToken);
        var cards = RefreshableCards(debts);
        if (cards.Count == 0)
        {
            return new RefreshStart(null, NothingToRefresh(debts));
        }

        var extRequestId = Guid.NewGuid().ToString("D");
        link.StartRefresh(extRequestId, _time.GetUtcNow());
        try
        {
            await _links.UpdateAsync(link, CancellationToken.None); // stored BEFORE the write, so a repeat can find it
        }
        catch (DbUpdateConcurrencyException ex)
        {
            throw new DebtManagerException(StatusCodes.Status409Conflict,
                "Another balance refresh for this shopper started at the same moment. Send the request again to follow it.", ex);
        }
        await SendRefreshAsync(link, extRequestId, cards, cancellationToken);
        _logger.LogInformation("Started balance refresh {ExtRequestId} for shopper {BuyerId} on cards {Cards}.",
            extRequestId, link.BuyerId, string.Join(",", cards));
        return new RefreshStart(extRequestId, null);
    }

    private static IReadOnlyList<string> RefreshableCards(IReadOnlyList<DebtView> debts) =>
        debts.Where(d => d.BalanceRefreshSupported).Select(d => d.DebtId).ToList();

    /// <summary>
    /// No debt can be refreshed now. If a card was refreshed so recently that Spinwheel will not take another
    /// request yet, its balance is as fresh as Spinwheel allows, so the debts are the answer (a repeat of a
    /// refresh that already finished lands here). Otherwise there is nothing to refresh.
    /// </summary>
    private static IReadOnlyList<DebtView> NothingToRefresh(IReadOnlyList<DebtView> debts)
    {
        if (debts.Any(d => d.BalanceRecentlyRefreshed))
        {
            return debts;
        }
        throw new DebtManagerException(StatusCodes.Status409Conflict,
            "None of your debts supports a balance refresh, so there is nothing to refresh.");
    }

    private async Task SendRefreshAsync(SpinwheelLink link, string extRequestId, IReadOnlyList<string> cards,
        CancellationToken cancellationToken)
    {
        try
        {
            await _spinwheel.RequestBalanceRefreshAsync(link.SpinwheelUserId, extRequestId, cards);
        }
        catch (SpinwheelFailure failure)
        {
            // Refused ("already done", in progress), dropped or unreadable: Spinwheel's record decides.
            if (await FindRefreshAsync(link.SpinwheelUserId, extRequestId, cancellationToken))
            {
                return;
            }
            if (failure.Kind is SpinwheelFailureKind.UnknownOutcome or SpinwheelFailureKind.Unavailable)
            {
                // It may still land; the stored key lets the next request find or resend it.
                throw DebtManagerException.From(failure);
            }
            // A real refusal and nothing holds the key: forget it so the next request starts cleanly.
            await ClearRefreshAsync(link);
            throw DebtManagerException.From(failure);
        }
    }

    /// <summary>True when Spinwheel holds a refresh with this extRequestId; false when it has none.</summary>
    private async Task<bool> FindRefreshAsync(string spinwheelUserId, string extRequestId, CancellationToken cancellationToken)
    {
        try
        {
            var transactions = await _spinwheel.GetRefreshStatusAsync(spinwheelUserId, extRequestId, cancellationToken);
            return transactions.Count > 0;
        }
        catch (SpinwheelFailure failure) when (failure.Kind == SpinwheelFailureKind.NotFound)
        {
            return false;
        }
        catch (SpinwheelFailure failure)
        {
            throw DebtManagerException.From(failure);
        }
    }

    private async Task<IReadOnlyList<RefreshLiabilitiesTransaction>> WaitForRefreshAsync(string spinwheelUserId,
        string extRequestId, DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        var remaining = deadline - _time.GetUtcNow();
        using var window = remaining > TimeSpan.Zero
            ? new CancellationTokenSource(remaining, _time)
            : new CancellationTokenSource();
        if (remaining <= TimeSpan.Zero) window.Cancel();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, window.Token);

        try
        {
            while (true)
            {
                IReadOnlyList<RefreshLiabilitiesTransaction> transactions;
                try
                {
                    transactions = await _spinwheel.GetRefreshStatusAsync(spinwheelUserId, extRequestId, linked.Token);
                }
                catch (SpinwheelFailure failure)
                {
                    throw DebtManagerException.From(failure);
                }

                if (transactions.Count > 0 && transactions.All(IsTerminal))
                {
                    return transactions;
                }
                await Task.Delay(RefreshPollInterval, _time, linked.Token);
            }
        }
        catch (OperationCanceledException) when (window.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Balance refresh {ExtRequestId} still running after {Window}s.", extRequestId, RefreshWindow.TotalSeconds);
            throw new DebtManagerException(StatusCodes.Status409Conflict,
                "The balance refresh is still running at Spinwheel. Ask again shortly; the next request picks up this refresh.");
        }
    }

    private static bool IsTerminal(RefreshLiabilitiesTransaction t) =>
        t.RefreshTransactionStatus == RefreshTransactionStatus.Completed
        || t.RefreshTransactionStatus == RefreshTransactionStatus.Failed;

    /// <summary>The refresh is over: forget its key, unless a newer refresh has replaced it meanwhile.</summary>
    private async Task SettleRefreshAsync(string buyerId, string extRequestId)
    {
        using var turn = await _locks.AcquireAsync("refresh:" + buyerId, CancellationToken.None);
        var link = await _links.FirstOrDefaultAsync(new SpinwheelLinkByBuyerSpecification(buyerId), CancellationToken.None);
        if (link?.PendingRefreshId == extRequestId)
        {
            await ClearRefreshAsync(link);
        }
    }

    private async Task ClearRefreshAsync(SpinwheelLink link)
    {
        link.ClearRefresh();
        try
        {
            await _links.UpdateAsync(link, CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            // Someone else changed it first; their state wins and is checked against Spinwheel next time.
            _logger.LogInformation(ex, "Refresh key of shopper {BuyerId} changed concurrently.", link.BuyerId);
        }
    }

    // ---------------------------------------------------------------- shared

    private async Task<SpinwheelLink> RequireLinkAsync(string buyerId, CancellationToken cancellationToken) =>
        await _links.FirstOrDefaultAsync(new SpinwheelLinkByBuyerSpecification(buyerId), cancellationToken)
        ?? throw DebtManagerException.NotLinked();

    private async Task<IReadOnlyList<DebtView>> ReadDebtsAsync(string spinwheelUserId, CancellationToken cancellationToken)
    {
        try
        {
            var profile = await _spinwheel.GetUserAsync(spinwheelUserId, cancellationToken);
            return DebtMapper.ToDebts(profile, _logger);
        }
        catch (SpinwheelFailure failure) when (failure.Kind == SpinwheelFailureKind.NotFound)
        {
            throw new DebtManagerException(StatusCodes.Status404NotFound,
                "Spinwheel no longer knows the linked Spinwheel user.", failure);
        }
        catch (SpinwheelFailure failure)
        {
            throw DebtManagerException.From(failure);
        }
    }

    private static DebtView? FindDebt(IReadOnlyList<DebtView> debts, string debtId) =>
        debts.FirstOrDefault(d => string.Equals(d.DebtId, debtId, StringComparison.Ordinal));
}

/// <summary>The outcome for one debt of a make-payable request.</summary>
public sealed record PayableResult(string DebtId, bool Saved, string? Reason, bool CanBePaid);
