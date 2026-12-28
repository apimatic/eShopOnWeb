using System.Security.Claims;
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

public class ListPlansRequest : BaseRequest
{
    public CancellationToken Cancellation { get; init; }
}

/// <summary>
/// Lists the subscription plans offered by the configured Maxio product family
/// </summary>
public class SubscriptionPlansEndpoint : IEndpoint<IResult, ListPlansRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, CancellationToken ct) =>
            {
                return await HandleAsync(new ListPlansRequest { Cancellation = ct }, service);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ListPlansRequest request, ISubscriptionService service)
    {
        var response = new ListSubscriptionPlansResponse(request.CorrelationId());
        response.Plans.AddRange(await service.ListPlansAsync(request.Cancellation));
        return Results.Ok(response);
    }
}
