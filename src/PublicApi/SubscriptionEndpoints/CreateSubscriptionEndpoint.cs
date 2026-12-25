using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class CreateSubscriptionEndpoint : IEndpoint<IResult, SubscribeRequest, MaxioSubscriptionService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CreateSubscriptionEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
                async (SubscribeRequest request, MaxioSubscriptionService service) =>
                    await HandleAsync(request, service))
            .RequireAuthorization()
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .Produces<SubscribeResponse>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, MaxioSubscriptionService service)
    {
        var context = _httpContextAccessor.HttpContext;
        if (context is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status500InternalServerError,
                title: "Request context unavailable.");
        }

        var idempotencyKey = context.Request.Headers["Idempotency-Key"].ToString();
        try
        {
            var result = await service.SubscribeAsync(
                context.User,
                request,
                idempotencyKey,
                context.TraceIdentifier,
                context.RequestAborted);

            if (result.Pending)
            {
                return Results.Accepted("/api/my-subscriptions", new SubscribeResponse("pending", null));
            }

            var body = new SubscribeResponse(result.Created ? "created" : "existing", result.Subscription);
            return result.Created
                ? Results.Created("/api/my-subscriptions", body)
                : Results.Ok(body);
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
