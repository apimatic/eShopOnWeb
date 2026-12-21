using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Links an eShopOnWeb user (identified by their JWT name claim) to the Spinwheel user that
/// holds their debts. Each eShop user links exactly one Spinwheel user. The row also carries the
/// id of the balance-refresh currently running for this user, so a second refresh request picks up
/// the running refresh rather than starting another, and so the single-flight survives a restart.
/// </summary>
public class SpinwheelUserLink : BaseEntity, IAggregateRoot
{
    public string EShopUserName { get; private set; }
    public string SpinwheelUserId { get; private set; }

    /// <summary>
    /// The <c>extRequestId</c> of the balance refresh currently in progress for this user, or null
    /// when none is running.
    /// </summary>
    public string? ActiveRefreshRequestId { get; private set; }

    public SpinwheelUserLink(string eShopUserName, string spinwheelUserId)
    {
        EShopUserName = Guard.Against.NullOrEmpty(eShopUserName, nameof(eShopUserName));
        SpinwheelUserId = Guard.Against.NullOrEmpty(spinwheelUserId, nameof(spinwheelUserId));
    }

    public void SetSpinwheelUserId(string spinwheelUserId)
    {
        SpinwheelUserId = Guard.Against.NullOrEmpty(spinwheelUserId, nameof(spinwheelUserId));
    }

    public void SetActiveRefreshRequestId(string extRequestId)
    {
        ActiveRefreshRequestId = Guard.Against.NullOrEmpty(extRequestId, nameof(extRequestId));
    }

    public void ClearActiveRefreshRequestId()
    {
        ActiveRefreshRequestId = null;
    }
}
