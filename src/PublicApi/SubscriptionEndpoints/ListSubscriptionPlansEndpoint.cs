using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscription plans published in the configured Maxio product family.
/// </summary>
public sealed class ListSubscriptionPlansEndpoint : IEndpoint<IResult, ListSubscriptionPlansRequest, ISubscriptionService>
{
    private readonly IHttpContextAccessor _accessor;

    public ListSubscriptionPlansEndpoint(IHttpContextAccessor accessor) => _accessor = accessor;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ISubscriptionService service) =>
            {
                return await HandleAsync(new ListSubscriptionPlansRequest(), service);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ListSubscriptionPlansRequest request, ISubscriptionService service)
    {
        var response = new ListSubscriptionPlansResponse(request.CorrelationId());
        try
        {
            var plans = await service.GetPlansAsync(_accessor.HttpContext!.RequestAborted);
            response.Plans.AddRange(plans.Plans.Select(p => new SubscriptionPlanDto
            {
                Handle = p.Handle,
                Name = p.Name,
                Price = p.Price,
                Interval = p.Interval,
                IntervalUnit = p.IntervalUnit,
                PricePointHandle = p.PricePointHandle,
                PricePointId = p.PricePointId
            }));
            response.Truncated = plans.Truncated;
            return Results.Ok(response);
        }
        catch (SubscriptionGatewayException ex)
        {
            return SubscriptionEndpointSupport.Failure(ex);
        }
    }
}
