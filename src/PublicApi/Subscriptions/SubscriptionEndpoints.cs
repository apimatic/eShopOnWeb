using System;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record SubscribeRequest(string ProductHandle);

public static class SubscriptionEndpoints
{
    private static readonly AuthorizeAttribute Bearer = new() { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme };
    public static void MapSubscriptionEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", (SubscriptionService service, HttpContext context) =>
            Execute(async () => Results.Ok(await service.Plans(context.RequestAborted))))
            .RequireAuthorization(Bearer).WithTags("SubscriptionEndpoints");
        app.MapGet("api/my-subscriptions", (SubscriptionService service, HttpContext context) =>
            Execute(async () =>
            {
                var id = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
                return id == null ? Results.Unauthorized() : Results.Ok(await service.Mine(id, context.RequestAborted));
            })).RequireAuthorization(Bearer).WithTags("SubscriptionEndpoints");
        app.MapPost("api/subscriptions", (SubscribeRequest request, SubscriptionService service, HttpContext context) =>
            Execute(async () =>
            {
                var id = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
                return id == null ? Results.Unauthorized() : Results.Ok(await service.Subscribe(id, request.ProductHandle, context.RequestAborted));
            })).RequireAuthorization(Bearer).WithTags("SubscriptionEndpoints");
    }

    private static async Task<IResult> Execute(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
        catch (UnauthorizedAccessException) { return Results.Unauthorized(); }
        catch (SignupPendingException) { return Results.Json(new { error = "Signup is being reconciled. Retry later or contact support if it remains pending." }, statusCode: 202); }
        catch (MaxioException ex) when (ex.Status == HttpStatusCode.UnprocessableEntity) { return Results.UnprocessableEntity(new { error = "The billing service could not accept this request. Contact support." }); }
        catch (MaxioException) { return Results.Json(new { error = "The billing service is temporarily unavailable." }, statusCode: 503); }
        catch (HttpRequestException) { return Results.Json(new { error = "The billing service is temporarily unavailable." }, statusCode: 503); }
        catch (TaskCanceledException) { return Results.Json(new { error = "The billing service is temporarily unavailable." }, statusCode: 503); }
        catch (InvalidOperationException) { return Results.Json(new { error = "Billing is not available." }, statusCode: 503); }
    }
}
