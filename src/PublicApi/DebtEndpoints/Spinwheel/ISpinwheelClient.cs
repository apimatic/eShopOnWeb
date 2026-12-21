using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints.Spinwheel;

/// <summary>A billing address in Spinwheel's shape (student-loan update only).</summary>
internal record SpinwheelAddress(
    string AddressLine1,
    string? AddressLine2,
    string City,
    string State,
    string Zip);

/// <summary>
/// Thin HTTP wrapper over the Spinwheel REST API. Every method throws
/// <see cref="SpinwheelException"/> when Spinwheel returns a non-success response or the
/// call cannot be completed.
/// </summary>
internal interface ISpinwheelClient
{
    /// <summary>GET /v1/users?userId= — the cached user profile with liabilities.</summary>
    Task<UserData> GetUserAsync(string userId, CancellationToken ct);

    /// <summary>PATCH /v1/users/{userId}/creditCards/{creditCardId} (secure host).</summary>
    Task PatchCreditCardAsync(string userId, string creditCardId, string? accountNumber,
        string? expiryMonth, string? expiryYear, CancellationToken ct);

    /// <summary>PATCH /v1/users/{userId}/studentLoans/{studentLoanId} (standard host).</summary>
    Task PatchStudentLoanAsync(string userId, string studentLoanId, string? accountNumber,
        SpinwheelAddress? billingAddress, CancellationToken ct);

    /// <summary>PATCH for an auto/home/personal/miscellaneous liability (standard host).</summary>
    Task PatchSimpleLoanAsync(string userId, DebtKind kind, string liabilityId, string accountNumber,
        CancellationToken ct);

    /// <summary>POST /v1/users/{userId}/liabilities/paymentRails — resolve which debts can be paid.</summary>
    Task<IReadOnlyList<PaymentRailResult>> ResolvePaymentRailsAsync(string userId,
        IReadOnlyDictionary<DebtKind, List<string>> idsByKind, CancellationToken ct);

    /// <summary>POST /v1/users/{userId}/liabilities/refresh — start a real-time balance refresh.</summary>
    Task<IReadOnlyList<RefreshTransaction>> StartRefreshAsync(string userId, string extRequestId,
        IEnumerable<string> creditCardIds, CancellationToken ct);

    /// <summary>GET /v1/users/{userId}/liabilities/refresh/{extRequestId} — poll a refresh.</summary>
    Task<IReadOnlyList<RefreshTransaction>> GetRefreshStatusAsync(string userId, string extRequestId,
        CancellationToken ct);
}
