using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, MaxioSubscriptionBillingService>
{
    private readonly IHttpContextAccessor _contextAccessor;

    public SubscriptionPlansEndpoint(IHttpContextAccessor contextAccessor)
    {
        _contextAccessor = contextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MaxioSubscriptionBillingService billingService) =>
            {
                return await HandleAsync(billingService);
            })
            .Produces<SubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        MaxioSubscriptionBillingService billingService)
    {
        try
        {
            return Results.Ok(await billingService.GetPlansAsync(_contextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None));
        }
        catch (MaxioBillingException exception)
        {
            return SubscriptionEndpointErrors.ToProblem(exception);
        }
    }
}
