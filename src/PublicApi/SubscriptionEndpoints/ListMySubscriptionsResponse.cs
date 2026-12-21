using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse()
    {
    }

    public List<UserSubscriptionDto> Subscriptions { get; set; } = new();

    public static ListMySubscriptionsResponse FromModels(IEnumerable<ApplicationCore.Models.UserSubscription> subscriptions) =>
        new()
        {
            Subscriptions = subscriptions.Select(UserSubscriptionDto.FromModel).ToList()
        };
}
