using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.DebtAggregate;

/// <summary>
/// Links a signed-in shopper (by the user name their JWT carries) to the Spinwheel user that holds their debts.
/// Also remembers which balance refresh the app started last and which one a shopper was last answered with,
/// so a later request can pick up a refresh that was still running rather than start another.
/// </summary>
public class SpinwheelLink : BaseEntity, IAggregateRoot
{
    public string ShopperName { get; private set; }
    public string SpinwheelUserId { get; private set; }

    /// <summary>The highest refresh number this app knows Spinwheel accepted for the user (0 = none yet).</summary>
    public int RefreshSequence { get; private set; }

    /// <summary>The highest refresh number whose result was handed back to the shopper (0 = none yet).</summary>
    public int DeliveredRefresh { get; private set; }

    public DateTimeOffset LinkedOn { get; private set; }

    #pragma warning disable CS8618 // Required by Entity Framework
    private SpinwheelLink() { }

    public SpinwheelLink(string shopperName, string spinwheelUserId)
    {
        Guard.Against.NullOrWhiteSpace(shopperName, nameof(shopperName));
        Guard.Against.NullOrWhiteSpace(spinwheelUserId, nameof(spinwheelUserId));
        ShopperName = shopperName;
        SpinwheelUserId = spinwheelUserId;
        LinkedOn = DateTimeOffset.UtcNow;
    }

    /// <summary>Records that refresh <paramref name="sequence"/> exists at Spinwheel. Never moves backwards.</summary>
    public void RecordRefresh(int sequence)
    {
        if (sequence > RefreshSequence) RefreshSequence = sequence;
    }

    /// <summary>Records that the shopper was answered with refresh <paramref name="sequence"/>. Never moves backwards.</summary>
    public void RecordDelivered(int sequence)
    {
        if (sequence > DeliveredRefresh) DeliveredRefresh = sequence;
        RecordRefresh(sequence);
    }
}
