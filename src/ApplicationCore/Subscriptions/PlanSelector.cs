using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// Identifies the plan a shopper wants, either by its stable handle or by its billing-system id.
/// </summary>
public sealed record PlanSelector
{
    private PlanSelector(string? handle, long? id)
    {
        Handle = handle;
        Id = id;
    }

    public string? Handle { get; }

    public long? Id { get; }

    public static PlanSelector ByHandle(string handle)
    {
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(handle));
        }

        return new PlanSelector(handle.Trim(), null);
    }

    public static PlanSelector ById(long id)
    {
        if (id <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(id), "A plan id must be positive.");
        }

        return new PlanSelector(null, id);
    }

    public bool Matches(SubscriptionPlan plan) =>
        Id is not null
            ? plan.Id == Id
            : string.Equals(plan.Handle, Handle, StringComparison.OrdinalIgnoreCase);

    public override string ToString() => Id is not null ? $"id {Id}" : $"handle '{Handle}'";
}
