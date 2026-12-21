using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse()
    {
    }

    public List<SubscriptionPlanDto> Plans { get; set; } = new();

    public static ListSubscriptionPlansResponse FromModels(IEnumerable<ApplicationCore.Models.SubscriptionPlan> plans) =>
        new()
        {
            Plans = plans.Select(plan => new SubscriptionPlanDto
            {
                Handle = plan.Handle,
                Name = plan.Name,
                Description = plan.Description,
                Price = plan.Price,
                Interval = plan.Interval,
                IntervalUnit = plan.IntervalUnit,
                RequiresPaymentMethod = plan.RequiresPaymentMethod
            }).ToList()
        };
}
