using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

public sealed class UserSubscriptionsByUserSpec : Specification<UserSubscription>
{
    public UserSubscriptionsByUserSpec(string userId)
    {
        Query.Where(s => s.UserId == userId);
    }
}

public sealed class UserSubscriptionByUserAndPlanSpec : Specification<UserSubscription>
{
    public UserSubscriptionByUserAndPlanSpec(string userId, string planHandle)
    {
        Query.Where(s => s.UserId == userId && s.PlanHandle == planHandle);
    }
}
