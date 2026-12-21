using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

public class UserSubscriptionByMaxioSubscriptionIdSpecification : Specification<UserSubscription>
{
    public UserSubscriptionByMaxioSubscriptionIdSpecification(long maxioSubscriptionId)
    {
        Query.Where(subscription => subscription.MaxioSubscriptionId == maxioSubscriptionId);
    }
}