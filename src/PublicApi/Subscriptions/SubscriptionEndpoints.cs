using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionEndpoints : IEndpoint<IResult, SubscriptionService>
{
    public Task<IResult> HandleAsync(SubscriptionService service) => Plans(service, CancellationToken.None);
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", Plans).RequireAuthorization().WithTags("Subscriptions");
        app.MapPost("api/subscriptions", Subscribe).RequireAuthorization().WithTags("Subscriptions");
        app.MapGet("api/my-subscriptions", Mine).RequireAuthorization().WithTags("Subscriptions");
    }

    private static async Task<IResult> Plans(SubscriptionService service, CancellationToken ct)
    {
        try { return Results.Ok(await service.Plans(ct)); }
        catch (MaxioException) { return Results.Problem("Billing service is unavailable.", statusCode: 502); }
    }
    private static async Task<IResult> Mine(HttpContext http, SubscriptionService service, CancellationToken ct)
    {
        var user = await service.User(http.User.Identity?.Name);
        if (user == null) return Results.Unauthorized();
        try { return Results.Ok(await service.Mine(user, ct)); }
        catch (MaxioException) { return Results.Problem("Billing service is unavailable.", statusCode: 502); }
    }
    private static async Task<IResult> Subscribe(SubscribeRequest request, HttpContext http, SubscriptionService service, CancellationToken ct)
    {
        var user = await service.User(http.User.Identity?.Name);
        if (user == null) return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email)) return Results.Problem("Your account must have an email address.", statusCode: 400);
        if (string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 128) return Results.Problem("A valid productHandle is required.", statusCode: 400);
        try
        {
            var result = await service.Subscribe(user, request.ProductHandle, ct);
            if (result == null) return Results.NotFound(new { message = "Plan not found." });
            return result.Pending ? Results.Accepted(value: new { message = "Enrollment is being reconciled; check again later." }) : Results.Ok(result.Subscription);
        }
        catch (MaxioException) { return Results.Problem("Billing service could not confirm enrollment. Check again before retrying.", statusCode: 502); }
    }
}
