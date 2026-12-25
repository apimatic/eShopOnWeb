using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, MaxioSubscriptionBillingService>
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
            async (SubscribeRequest request, MaxioSubscriptionBillingService billing) => await HandleAsync(request, billing))
            .Produces<SubscriptionOperationResponse>()
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(422)
            .ProducesProblem(502)
            .ProducesProblem(503)
            .ProducesProblem(504)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, MaxioSubscriptionBillingService billing)
    {
        try
        {
            var context = _httpContextAccessor.HttpContext!;
            var response = await billing.SubscribeAsync(context.User, request, context.RequestAborted);
            return response.IsPending
                ? Results.Accepted("/api/my-subscriptions", response)
                : Results.Ok(response);
        }
        catch (MaxioBillingException exception)
        {
            return Results.Problem(statusCode: exception.HttpStatusCode, title: exception.Message);
        }
    }
}
