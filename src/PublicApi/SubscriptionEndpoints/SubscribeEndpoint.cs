using System;
using System.Collections.Generic;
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
            .ForShopper()
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .Produces<SubscribeResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context, ISubscriptionBilling billing)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle))
            return Results.ValidationProblem(new Dictionary<string, string[]>() { ["productHandle"] = new[] { "Choose a plan." } });

        var user = await context.GetShopperAsync();
        if (user == null)
            return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email))
            return Results.Problem(statusCode: 422, title: "Your account needs a billing email.");

        var enrollment = await billing.SubscribeAsync(user.Id, user.Email, request.ProductHandle, context.RequestAborted);
        var response = new SubscribeResponse(request.CorrelationId()) { Subscription = enrollment.Subscription };
        return enrollment.Created ? Results.Created("/api/my-subscriptions", response) : Results.Ok(response);
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SubscribeRequest : BaseRequest
{
    public string? ProductHandle { get; init; }
}

public sealed class SubscribeResponse : BaseResponse
{
    public SubscribeResponse() { }

    public SubscribeResponse(Guid correlationId) : base(correlationId) { }

    public required Subscription Subscription { get; init; }
}
