using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscription plans a shopper can subscribe to
/// </summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, ListSubscriptionPlansRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext context, UserManager<ApplicationUser> userManager, ISubscriptionBillingService billing) =>
            {
                return await SubscriptionEndpointSupport.ExecuteAsync(context, userManager,
                    _ => HandleAsync(new ListSubscriptionPlansRequest { CancellationToken = context.RequestAborted }, billing));
            })
            .Produces<ListSubscriptionPlansResponse>()
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .WithTags(SubscriptionEndpointSupport.Tag);
    }

    public async Task<IResult> HandleAsync(ListSubscriptionPlansRequest request, ISubscriptionBillingService billing)
    {
        var catalog = await billing.GetPlansAsync(request.CancellationToken);

        var response = new ListSubscriptionPlansResponse(request.CorrelationId())
        {
            Truncated = catalog.Truncated,
        };
        response.Plans.AddRange(catalog.Plans.Select(SubscriptionPlanDto.From));
        return Results.Ok(response);
    }
}
