using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Spinwheel;
using Microsoft.Extensions.Logging;
using SpinwheelApi.Models;
using RefreshTransactionStatus = SpinwheelApi.Models.Enums.RefreshTransactionStatus;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// The debt manager: links a shopper to their Spinwheel user and carries out the four debt features on that user's
/// debts only. Every Spinwheel call goes through <see cref="SpinwheelGateway"/>.
/// </summary>
public sealed partial class DebtManager
{
    /// <summary>How long a balance refresh may take before the shopper is told it is still running.</summary>
    public static readonly TimeSpan RefreshWait = TimeSpan.FromSeconds(60);

    /// <summary>A finished refresh started this recently is the answer to a repeated refresh request.</summary>
    public static readonly TimeSpan RefreshReuseWindow = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan StatusReadBudget = TimeSpan.FromSeconds(15);
    private const int MaxPayableDebts = 50;
    private const int ParallelSaves = 4;

    private readonly SpinwheelGateway _gateway;
    private readonly DebtLinkStore _store;
    private readonly KeyedLock _locks;
    private readonly TimeProvider _time;
    private readonly ILogger<DebtManager> _logger;

    public DebtManager(SpinwheelGateway gateway, DebtLinkStore store, KeyedLock locks, TimeProvider time, ILogger<DebtManager> logger)
    {
        _gateway = gateway;
        _store = store;
        _locks = locks;
        _time = time;
        _logger = logger;
    }

    // ---- Link -------------------------------------------------------------------------------------------------

    public async Task<string> LinkAsync(string? shopperName, string? spinwheelUserId, CancellationToken requestAborted)
    {
        var userId = spinwheelUserId?.Trim();
        if (string.IsNullOrEmpty(userId) || userId.Length > 100 || !UserIdPattern().IsMatch(userId))
        {
            throw new DebtManagerException(400, "userId must be the Spinwheel user ID (letters, digits and dashes).");
        }

        var name = RequireName(shopperName);
        using (await _locks.AcquireAsync(ShopperKey(name), requestAborted))
        using (await _locks.AcquireAsync("spinwheel-user:" + userId, requestAborted))
        {
            var shopper = await RequireShopperAsync(name);
            var current = await _store.GetLinkedUserIdAsync(shopper);
            if (current == userId)
            {
                return userId; // already linked: the repeat is the same success
            }
            if (current is not null)
            {
                throw new DebtManagerException(409, "Your account is already linked to a different Spinwheel user.");
            }

            var others = await _store.GetShoppersLinkedToAsync(userId);
            if (others.Any(o => o.Id != shopper.Id))
            {
                throw new DebtManagerException(409, "This Spinwheel user is already linked to another shopper.");
            }

            try
            {
                await _gateway.GetUserAsync(userId, requestAborted);
            }
            catch (SpinwheelCallException ex) when (ex.ProviderStatus is 400 or 404)
            {
                throw new DebtManagerException(404, $"Spinwheel has no user with ID {userId}.");
            }

            await _store.LinkAsync(shopper, userId);
            _logger.LogInformation("Shopper {Shopper} linked Spinwheel user {SpinwheelUserId}", shopper.Id, userId);
            return userId;
        }
    }

    // ---- Feature 1: debts --------------------------------------------------------------------------------------

    public async Task<List<DebtDto>> ListDebtsAsync(string? shopperName, CancellationToken requestAborted)
    {
        var userId = await RequireLinkedUserAsync(shopperName);
        var liabilities = await ReadLiabilitiesAsync(userId, requestAborted);
        return DebtProjection.ToDtos(liabilities, _logger);
    }

    // ---- Feature 2: account details ----------------------------------------------------------------------------

    public async Task SaveDetailsAsync(string? shopperName, string? debtId, DebtDetailsDto? details, CancellationToken requestAborted)
    {
        var validated = DebtDetailsValidator.Validate(details);
        var userId = await RequireLinkedUserAsync(shopperName);
        var liabilities = await ReadLiabilitiesAsync(userId, requestAborted);
        await SaveOneAsync(userId, liabilities, debtId, validated);
    }

    // ---- Feature 3: make debts payable -------------------------------------------------------------------------

    public async Task<List<PayableDebtResultDto>> MakePayableAsync(string? shopperName, IReadOnlyList<PayableDebtDto>? debts, CancellationToken requestAborted)
    {
        if (debts is null || debts.Count == 0)
        {
            throw new DebtManagerException(400, "Send at least one debt with its debtId and details.");
        }
        if (debts.Count > MaxPayableDebts)
        {
            throw new DebtManagerException(400, $"Send at most {MaxPayableDebts} debts at a time.");
        }
        if (debts.Any(d => d is null || string.IsNullOrWhiteSpace(d.DebtId)))
        {
            throw new DebtManagerException(400, "Every debt needs its debtId.");
        }
        var duplicate = debts.GroupBy(d => d.DebtId!.Trim(), StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            throw new DebtManagerException(400, $"Debt {duplicate.Key} is listed more than once.");
        }

        var userId = await RequireLinkedUserAsync(shopperName);
        var liabilities = await ReadLiabilitiesAsync(userId, requestAborted);

        var results = debts.Select(d => new PayableDebtResultDto { DebtId = d.DebtId!.Trim() }).ToArray();
        using var gate = new SemaphoreSlim(ParallelSaves);
        await Task.WhenAll(debts.Select(async (debt, index) =>
        {
            await gate.WaitAsync(CancellationToken.None);
            try
            {
                var validated = DebtDetailsValidator.Validate(debt);
                await SaveOneAsync(userId, liabilities, results[index].DebtId, validated);
                results[index].Saved = true;
            }
            catch (DebtManagerException ex)
            {
                results[index].Reason = ex.Reason;
            }
            catch (SpinwheelCallException ex)
            {
                results[index].Reason = ex.Reason;
            }
            finally
            {
                gate.Release();
            }
        }));

        // Ask Spinwheel again: saved details can change which debts can be paid.
        var after = await ReadLiabilitiesAsync(userId, requestAborted);
        foreach (var result in results)
        {
            result.CanBePaid = DebtProjection.Find(after, result.DebtId) is { } liability && DebtProjection.CanBePaid(liability);
        }

        _logger.LogInformation("Payable request for Spinwheel user {SpinwheelUserId}: {Saved}/{Total} saved, {Payable} payable",
            userId, results.Count(r => r.Saved), results.Length, results.Count(r => r.CanBePaid));
        return results.ToList();
    }

    // ---- Feature 4: refresh balances ---------------------------------------------------------------------------

    public async Task<List<DebtDto>> RefreshAsync(string? shopperName, CancellationToken requestAborted)
    {
        var readyBy = _time.GetUtcNow() + RefreshWait;
        var name = RequireName(shopperName);

        string userId;
        RefreshSlot slot;
        IReadOnlyList<RefreshLiabilitiesTransaction> transactions;
        using (await _locks.AcquireAsync(ShopperKey(name), requestAborted))
        {
            var shopper = await RequireShopperAsync(name);
            userId = await RequireLinkAsync(shopper);
            (slot, transactions) = await FindOrStartRefreshAsync(shopper, userId, readyBy, requestAborted);
        }

        transactions = await WaitForRefreshAsync(userId, slot, transactions, readyBy, requestAborted);

        var failed = transactions.Count(t => t.RefreshTransactionStatus == RefreshTransactionStatus.Failed);
        if (failed > 0)
        {
            _logger.LogWarning("Balance refresh {ExtRequestId} for Spinwheel user {SpinwheelUserId} finished with {Failed} of {Total} transactions failed; those debts keep their previous balance",
                slot.ExtRequestId, userId, failed, transactions.Count);
        }
        else
        {
            _logger.LogInformation("Balance refresh {ExtRequestId} for Spinwheel user {SpinwheelUserId} completed", slot.ExtRequestId, userId);
        }

        var liabilities = await ReadLiabilitiesAsync(userId, requestAborted);
        return DebtProjection.ToDtos(liabilities, _logger);
    }

    /// <summary>
    /// Settles the shopper's refresh against Spinwheel's own record: picks up the latest refresh when it is still
    /// running (or finished moments ago), else starts one. The stored slot is only a handle on Spinwheel's record; it
    /// never turns a request away.
    /// </summary>
    private async Task<(RefreshSlot Slot, IReadOnlyList<RefreshLiabilitiesTransaction> Transactions)> FindOrStartRefreshAsync(
        ApplicationUser shopper, string userId, DateTimeOffset readyBy, CancellationToken requestAborted)
    {
        var existing = await _store.GetRefreshAsync(shopper, userId);
        if (existing is not null)
        {
            var found = await _gateway.FindRefreshAsync(userId, existing.ExtRequestId, Bounded(readyBy, StatusReadBudget), requestAborted);
            if (found is not null)
            {
                if (found.Any(IsRunning) || _time.GetUtcNow() - existing.StartedAt <= RefreshReuseWindow)
                {
                    _logger.LogInformation("Picking up balance refresh {ExtRequestId} for Spinwheel user {SpinwheelUserId}", existing.ExtRequestId, userId);
                    return (existing, found);
                }
            }
            // Finished a while ago, or never reached Spinwheel: start a new one below.
        }

        var liabilities = await ReadLiabilitiesAsync(userId, requestAborted);
        var cards = liabilities.Where(DebtProjection.SupportsBalanceRefresh).Select(l => l.DebtId).Distinct().ToList();
        if (cards.Count == 0)
        {
            throw new DebtManagerException(409, "None of your debts supports a balance refresh, so there is nothing to refresh.");
        }

        var slot = new RefreshSlot(userId, "eshop-" + Guid.NewGuid().ToString("N"), _time.GetUtcNow());
        await _store.SetRefreshAsync(shopper, slot); // recorded before the send, so a dropped call can be found again

        try
        {
            var transactions = await _gateway.RequestBalanceRefreshAsync(userId, slot.ExtRequestId, cards, Bounded(readyBy, SpinwheelGateway.CallBudget));
            _logger.LogInformation("Started balance refresh {ExtRequestId} for Spinwheel user {SpinwheelUserId}: {Transactions}",
                slot.ExtRequestId, userId, string.Join(", ", transactions.Select(t => t.RefreshTransactionId)));
            return (slot, transactions);
        }
        catch (SpinwheelCallException sendFailure)
        {
            // The send failed or its answer was lost: Spinwheel's record says whether it landed.
            IReadOnlyList<RefreshLiabilitiesTransaction>? found = null;
            try
            {
                found = await _gateway.FindRefreshAsync(userId, slot.ExtRequestId, Bounded(readyBy, StatusReadBudget), requestAborted);
            }
            catch (SpinwheelCallException findFailure)
            {
                _logger.LogWarning("Could not settle balance refresh {ExtRequestId}: {Reason}", slot.ExtRequestId, findFailure.Reason);
            }

            if (found is not null)
            {
                return (slot, found);
            }
            if (!sendFailure.OutcomeUnknown)
            {
                await _store.ClearRefreshAsync(shopper, slot);
            }
            throw;
        }
    }

    private async Task<IReadOnlyList<RefreshLiabilitiesTransaction>> WaitForRefreshAsync(
        string userId, RefreshSlot slot, IReadOnlyList<RefreshLiabilitiesTransaction> transactions, DateTimeOffset readyBy, CancellationToken requestAborted)
    {
        while (transactions.Any(IsRunning))
        {
            var remaining = readyBy - _time.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                _logger.LogInformation("Balance refresh {ExtRequestId} for Spinwheel user {SpinwheelUserId} still running after {Wait}",
                    slot.ExtRequestId, userId, RefreshWait);
                throw new DebtManagerException(409,
                    "Your balance refresh is still running at Spinwheel. Ask for a refresh again shortly to get its result.");
            }

            await Task.Delay(remaining < PollInterval ? remaining : PollInterval, _time, requestAborted);
            try
            {
                var found = await _gateway.FindRefreshAsync(userId, slot.ExtRequestId, Bounded(readyBy, StatusReadBudget), requestAborted);
                if (found is not null)
                {
                    transactions = found;
                }
            }
            catch (SpinwheelCallException ex) when (!ex.IsRejection)
            {
                // A transient failure reading the status: keep waiting until the deadline.
                _logger.LogWarning("Reading balance refresh {ExtRequestId} failed: {Reason}", slot.ExtRequestId, ex.Reason);
            }
        }

        return transactions;
    }

    private static bool IsRunning(RefreshLiabilitiesTransaction transaction) =>
        transaction.RefreshTransactionStatus != RefreshTransactionStatus.Completed
        && transaction.RefreshTransactionStatus != RefreshTransactionStatus.Failed;

    private TimeSpan Bounded(DateTimeOffset readyBy, TimeSpan budget)
    {
        var remaining = readyBy - _time.GetUtcNow();
        if (remaining < TimeSpan.FromSeconds(1))
        {
            remaining = TimeSpan.FromSeconds(1);
        }
        return remaining < budget ? remaining : budget;
    }

    // ---- Shared ------------------------------------------------------------------------------------------------

    private async Task SaveOneAsync(string userId, IReadOnlyList<Liability> liabilities, string? debtId, ValidatedDetails details)
    {
        var liability = string.IsNullOrWhiteSpace(debtId) ? null : DebtProjection.Find(liabilities, debtId.Trim());
        if (liability is null)
        {
            throw new DebtManagerException(404, $"Spinwheel does not know a debt {debtId} for your linked user.");
        }

        var unsupported = DebtDetailsValidator.Unsupported(liability.Kind, details);
        if (unsupported is not null)
        {
            throw new DebtManagerException(400, unsupported);
        }

        // Repeats of the same debt take turns; each sends absolute values, so a repeat ends in the same state.
        using var turn = await _locks.AcquireAsync($"debt:{userId}:{liability.DebtId}", CancellationToken.None);
        try
        {
            switch (liability.Kind)
            {
                case DebtKind.CreditCard:
                    await _gateway.UpdateCreditCardAsync(userId, liability.DebtId, details.AccountNumber, details.CardExpiry);
                    break;
                case DebtKind.StudentLoan:
                    await _gateway.UpdateStudentLoanAsync(userId, liability.DebtId, details.AccountNumber, details.BillingAddress);
                    break;
                default:
                    await _gateway.UpdateLoanAccountNumberAsync(userId, liability.Kind, liability.DebtId, details.AccountNumber!);
                    break;
            }
        }
        catch (SpinwheelCallException ex) when (ex.ProviderStatus == 404)
        {
            throw new DebtManagerException(404, $"Spinwheel does not know a debt {liability.DebtId} for your linked user.");
        }

        _logger.LogInformation("Saved account details ({Fields}) of {Type} {DebtId} for Spinwheel user {SpinwheelUserId}",
            string.Join(", ", FieldNames(details)), liability.Kind.ToApiName(), liability.DebtId, userId);
    }

    private static IEnumerable<string> FieldNames(ValidatedDetails details)
    {
        if (details.AccountNumber is not null) yield return DetailNames.AccountNumber;
        if (details.BillingAddress is not null) yield return DetailNames.BillingAddress;
        if (details.CardExpiry is not null) yield return DetailNames.CardExpiry;
    }

    private async Task<IReadOnlyList<Liability>> ReadLiabilitiesAsync(string userId, CancellationToken requestAborted)
    {
        try
        {
            return DebtProjection.Liabilities(await _gateway.GetUserAsync(userId, requestAborted));
        }
        catch (SpinwheelCallException ex) when (ex.ProviderStatus == 404)
        {
            throw new DebtManagerException(404, "Spinwheel no longer knows your linked Spinwheel user.");
        }
    }

    private async Task<string> RequireLinkedUserAsync(string? shopperName)
    {
        var shopper = await RequireShopperAsync(RequireName(shopperName));
        return await RequireLinkAsync(shopper);
    }

    private async Task<string> RequireLinkAsync(ApplicationUser shopper) =>
        await _store.GetLinkedUserIdAsync(shopper)
        ?? throw new DebtManagerException(409, "Link your Spinwheel user first (PUT /api/debts/link with your userId).");

    private async Task<ApplicationUser> RequireShopperAsync(string name) =>
        await _store.FindShopperAsync(name)
        ?? throw new DebtManagerException(401, "Your shopper account was not found.");

    private static string RequireName(string? shopperName) =>
        string.IsNullOrWhiteSpace(shopperName)
            ? throw new DebtManagerException(401, "Sign in to use the debt manager.")
            : shopperName;

    private static string ShopperKey(string name) => "shopper:" + name.ToUpperInvariant();

    [GeneratedRegex(@"^[A-Za-z0-9_-]+$")]
    private static partial Regex UserIdPattern();
}

/// <summary>One debt in a <c>POST /api/debts/payable</c> request: its id and the details entered for it.</summary>
public class PayableDebtDto : DebtDetailsDto
{
    public string? DebtId { get; set; }
}
