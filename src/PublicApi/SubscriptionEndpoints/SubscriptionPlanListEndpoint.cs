using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListPlansRequest : BaseRequest { }

/// <summary>Lists the subscription plans on offer.</summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, ListPlansRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, HttpContext http) =>
                await HandleAsync(new ListPlansRequest(), service, http.RequestAborted))
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ListPlansRequest request, ISubscriptionService service) =>
        HandleAsync(request, service, CancellationToken.None);

    private async Task<IResult> HandleAsync(ListPlansRequest request, ISubscriptionService service, CancellationToken ct)
    {
        try
        {
            var plans = await service.GetPlansAsync(ct);
            return Results.Ok(new ListSubscriptionPlansResponse(request.CorrelationId()) { Plans = plans.Plans, Truncated = plans.Truncated });
        }
        catch (SubscriptionException ex)
        {
            return SubscriptionEndpointSupport.ToResult(ex);
        }
    }
}
