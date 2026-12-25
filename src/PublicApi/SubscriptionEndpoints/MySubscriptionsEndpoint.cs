using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, MaxioSubscriptionService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public MySubscriptionsEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
                async (MaxioSubscriptionService service) => await HandleAsync(service))
            .RequireAuthorization()
            .Produces<MySubscriptionsResponse>()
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
            var response = await service.GetMySubscriptionsAsync(
                context.User,
                context.TraceIdentifier,
                context.RequestAborted);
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
