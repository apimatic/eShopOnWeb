using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.DebtManagerAggregate;

/// <summary>
/// Links a shopper (identified by the same buyer id used for baskets and orders)
/// to the Spinwheel user that holds their debts. A shopper links exactly one
/// Spinwheel user, and a Spinwheel user belongs to exactly one shopper.
/// </summary>
public class SpinwheelUserLink : BaseEntity, IAggregateRoot
{
    public string BuyerId { get; private set; }
    public string SpinwheelUserId { get; private set; }
    public DateTime LinkedOnUtc { get; private set; }

    #pragma warning disable CS8618 // Required by Entity Framework
    private SpinwheelUserLink() { }

    public SpinwheelUserLink(string buyerId, string spinwheelUserId, DateTime linkedOnUtc)
    {
        Guard.Against.NullOrWhiteSpace(buyerId, nameof(buyerId));
        Guard.Against.NullOrWhiteSpace(spinwheelUserId, nameof(spinwheelUserId));
        BuyerId = buyerId;
        SpinwheelUserId = spinwheelUserId;
        LinkedOnUtc = linkedOnUtc;
    }
}
