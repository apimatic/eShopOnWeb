using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Enrolls the authenticated eShop user in a Maxio plan.
/// </summary>
public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, SubscriptionBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscribeEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (SubscribeRequest request, SubscriptionBillingService service) =>
                await HandleAsync(request, service))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(
        SubscribeRequest request,
        SubscriptionBillingService service)
    {
        var context = _httpContextAccessor.HttpContext!;
        return SubscriptionEndpointExecution.RunAsync(
            context,
            context.RequestAborted,
            async token => Results.Ok(await service.SubscribeAsync(
                context.User,
                request,
                context.TraceIdentifier,
                token)));
    }
}
