using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, MaxioSubscriptionService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscriptionPlansEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
                async (MaxioSubscriptionService service) => await HandleAsync(service))
            .RequireAuthorization()
            .Produces<SubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(MaxioSubscriptionService service)
    {
        var context = _httpContextAccessor.HttpContext;
        if (context is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status500InternalServerError,
                title: "Request context unavailable.");
        }

        try
        {
            var response = await service.GetPlansAsync(context.TraceIdentifier, context.RequestAborted);
            return Results.Ok(response);
        }
        catch (MaxioBillingException exception)
        {
            return Results.Problem(
                detail: exception.Detail,
                title: exception.Title,
                statusCode: exception.StatusCode,
                instance: context.Request.Path);
        }
    }
}
