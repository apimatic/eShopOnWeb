using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// The debt-manager's view of Spinwheel, keyed by the shopper's JWT identity (<c>callerId</c>).
/// Every method works on the debts of the Spinwheel user the shopper has linked.
/// Failures the endpoints must turn into a 4xx/5xx answer are raised as <see cref="SpinwheelException"/>.
/// </summary>
public interface ISpinwheelDebtService
{
    /// <summary>Link (or re-link) the signed-in shopper to their Spinwheel user id. Idempotent.</summary>
    void LinkUser(string callerId, string spinwheelUserId);

    /// <summary>Every debt Spinwheel holds for the linked user (feature 1).</summary>
    Task<IReadOnlyList<DebtView>> GetDebtsAsync(string callerId, CancellationToken cancellationToken);

    /// <summary>
    /// Save the account details for one of the linked user's debts (feature 2).
    /// Throws <see cref="SpinwheelException"/> with status 404 when the debt is unknown.
    /// </summary>
    Task SaveDetailsAsync(string callerId, string debtId, DebtDetailsInput details, CancellationToken cancellationToken);

    /// <summary>
    /// Save each debt's details independently, then re-read which debts can now be paid (feature 3).
    /// One debt's rejection does not stop the others.
    /// </summary>
    Task<IReadOnlyList<PayableResultItem>> MakePayableAsync(
        string callerId,
        IReadOnlyList<(string DebtId, DebtDetailsInput Details)> debts,
        CancellationToken cancellationToken);

    /// <summary>
    /// Refresh the balances that support it, wait up to 60s for the data, then return the debts
    /// (feature 4). Throws <see cref="SpinwheelException"/> with status 409 when nothing supports a
    /// refresh, or when the refresh is still running after 60s.
    /// </summary>
    Task<IReadOnlyList<DebtView>> RefreshBalancesAsync(string callerId, CancellationToken cancellationToken);
}
