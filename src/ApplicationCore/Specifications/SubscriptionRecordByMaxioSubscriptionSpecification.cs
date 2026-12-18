using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.ApplicationCore.Specifications;

public class SubscriptionRecordByMaxioSubscriptionSpecification : Specification<SubscriptionRecord>
{
    public SubscriptionRecordByMaxioSubscriptionSpecification(string userId, long maxioSubscriptionId)
    {
        Query.Where(record => record.UserId == userId && record.MaxioSubscriptionId == maxioSubscriptionId);
    }
}
