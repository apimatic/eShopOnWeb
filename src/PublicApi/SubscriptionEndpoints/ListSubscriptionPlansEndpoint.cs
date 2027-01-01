using System.Threading;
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
/// Lists the plans offered by the configured Maxio product family
/// </summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, ListPlansRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (ISubscriptionService service, CancellationToken ct) =>
            {
                return await HandleAsync(new ListPlansRequest(), service, ct);
            })
            .Produces<ListPlansResponse>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }

    public Task<IResult> HandleAsync(ListPlansRequest request, ISubscriptionService service) =>
        HandleAsync(request, service, CancellationToken.None);

    private Task<IResult> HandleAsync(ListPlansRequest request, ISubscriptionService service, CancellationToken ct) =>
        SubscriptionEndpointSupport.Run(async () =>
        {
            var plans = await service.GetPlansAsync(ct);
            return Results.Ok(new ListPlansResponse(request.CorrelationId()) { Plans = plans.Plans, IsTruncated = plans.IsTruncated });
        });
}
