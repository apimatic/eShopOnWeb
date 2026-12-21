using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints.Spinwheel;

/// <summary>
/// The debt manager. Every method operates on the Spinwheel user linked to the given eShop user, and
/// throws <see cref="DebtManagerException"/> (carrying a 4xx/5xx status and a caller-safe reason) when it
/// cannot carry out the request.
/// </summary>
public interface IDebtManagerService
{
    /// <summary>Links the eShop user to a Spinwheel user id, after confirming that Spinwheel knows it.</summary>
    Task LinkAsync(string eShopUserName, string spinwheelUserId, CancellationToken ct);

    /// <summary>Lists every debt Spinwheel holds for the linked user.</summary>
    Task<DebtsResponse> GetDebtsAsync(string eShopUserName, CancellationToken ct);

    /// <summary>Saves account details for one debt of the linked user.</summary>
    Task SaveDetailsAsync(string eShopUserName, string debtId, DebtDetailsInput details, CancellationToken ct);

    /// <summary>Saves details for each submitted debt, then reports which debts can now be paid.</summary>
    Task<MakeDebtsPayableResponse> MakePayableAsync(string eShopUserName, IReadOnlyList<PayableDebtInput> debts, CancellationToken ct);

    /// <summary>Refreshes balances for the linked user's debts that support it, then lists the debts.</summary>
    Task<DebtsResponse> RefreshBalancesAsync(string eShopUserName, CancellationToken ct);
}
