using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// Talks to the Spinwheel HTTP API over the configured standard and secure hosts.
/// </summary>
public interface ISpinwheelClient
{
    /// <summary>Lists the held debts for a Spinwheel user (GET /v1/users).</summary>
    Task<SpinwheelResult<IReadOnlyList<SpinwheelDebt>>> GetDebtsAsync(
        string spinwheelUserId, CancellationToken cancellationToken);

    /// <summary>Saves account details for one liability on the type-appropriate endpoint.</summary>
    Task<SaveDetailsOutcome> SaveDetailsAsync(
        string spinwheelUserId, DebtType type, string debtId, DebtDetailsInput details, CancellationToken cancellationToken);

    /// <summary>Resolves payment rails for the given liabilities (POST /liabilities/paymentRails).</summary>
    Task<SpinwheelResult<IReadOnlyList<PaymentRailOutcome>>> ResolvePaymentRailsAsync(
        string spinwheelUserId, IReadOnlyCollection<(string DebtId, DebtType Type)> debts, CancellationToken cancellationToken);

    /// <summary>Starts a real-time balance refresh for the given credit cards.</summary>
    Task<SpinwheelResult<bool>> StartRefreshAsync(
        string spinwheelUserId, string extRequestId, IReadOnlyCollection<string> creditCardIds, CancellationToken cancellationToken);

    /// <summary>Polls the status of a previously started refresh.</summary>
    Task<SpinwheelResult<RefreshStatus>> GetRefreshStatusAsync(
        string spinwheelUserId, string extRequestId, CancellationToken cancellationToken);
}
