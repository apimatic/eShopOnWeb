using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, HttpContext, ISubscriptionBilling>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", HandleAsync)
            .WithSubscriptionDefaults()
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .Produces<SubscribeResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context, ISubscriptionBilling billing)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle))
        {
            return Results.Problem(statusCode: 400, title: "A product handle is required.");
        }

        var shopper = await context.GetShopperAsync();
        if (shopper == null)
        {
            return Results.Unauthorized();
        }
        if (string.IsNullOrWhiteSpace(shopper.Email))
        {
            return Results.Problem(statusCode: 422, title: "An account email is required for billing.");
        }

        var enrollment = await billing.SubscribeAsync(shopper.Id, shopper.Email, request.ProductHandle,
            context.RequestAborted);
        if (enrollment == null)
        {
            return Results.Problem(statusCode: 400, title: "Choose an available subscription plan.");
        }

        var response = new SubscribeResponse(request, enrollment.Subscription);
        return enrollment.Created ? Results.Created("/api/my-subscriptions", response) : Results.Ok(response);
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SubscribeRequest : BaseRequest
{
    public string? ProductHandle { get; init; }
}

public sealed class SubscribeResponse(SubscribeRequest request, Subscription subscription)
    : BaseResponse(request.CorrelationId())
{
    public Subscription Subscription { get; } = subscription;
}
