using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeRequest : BaseRequest
{
    public string? ProductHandle { get; init; }
}

public sealed class SubscribeResponse(Guid correlationId, ShopperSubscription subscription) : BaseResponse(correlationId)
{
    public ShopperSubscription Subscription { get; } = subscription;
}

public sealed class SubscribeEndpoint : IEndpoint<IResult, HttpContext, BillingRequest, SubscribeRequest>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapPost("api/subscriptions", HandleAsync)
        .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
        .Produces<SubscribeResponse>().Produces(202).ProducesProblem(400).ProducesProblem(422).WithTags("SubscriptionEndpoints");

    public Task<IResult> HandleAsync(HttpContext context, BillingRequest request, SubscribeRequest input) =>
        request.RunAsync(context, async (billing, user, ct) =>
        {
            if (string.IsNullOrWhiteSpace(input.ProductHandle))
                return Results.Problem("productHandle is required.", statusCode: 400);
            if (string.IsNullOrWhiteSpace(user.Email))
                return Results.Problem("An account email is required.", statusCode: 422);

            var subscription = await billing.SubscribeAsync(user.Id, user.Email, input.ProductHandle, ct);
            return Results.Ok(new SubscribeResponse(input.CorrelationId(), subscription));
        });
}
