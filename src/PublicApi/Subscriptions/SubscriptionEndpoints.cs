using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record SubscribeRequest(string? PlanHandle);

public sealed class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api").RequireAuthorization(policy =>
            policy.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme).RequireAuthenticatedUser());
        group.MapGet("/subscription-plans", (SubscriptionService service, ILogger<SubscriptionEndpoints> log, CancellationToken ct) =>
            Execute(() => service.Plans(ct), log)).WithTags("Subscriptions");
        group.MapGet("/my-subscriptions", async (ClaimsPrincipal principal, UserManager<ApplicationUser> users,
            SubscriptionService service, ILogger<SubscriptionEndpoints> log, CancellationToken ct) =>
        {
            var user = await users.GetUserAsync(principal);
            return user == null ? Results.Unauthorized() : await Execute(() => service.Mine(user, ct), log);
        }).WithTags("Subscriptions");
        group.MapPost("/subscriptions", async (SubscribeRequest request, ClaimsPrincipal principal, UserManager<ApplicationUser> users,
            SubscriptionService service, ILogger<SubscriptionEndpoints> log, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.PlanHandle) || request.PlanHandle.Length > 200)
                return Results.BadRequest(new { error = "A planHandle of at most 200 characters is required." });
            var user = await users.GetUserAsync(principal);
            return user == null ? Results.Unauthorized() : await Execute(() => service.Subscribe(user, request.PlanHandle, ct), log);
        }).WithTags("Subscriptions");
    }

    private static async Task<IResult> Execute<T>(Func<Task<T>> action, ILogger log)
    {
        try { return Results.Ok(await action()); }
        catch (InvalidPlanException) { return Results.BadRequest(new { error = "The plan is not available." }); }
        catch (BillingPendingException) { return Results.Conflict(new { error = "The billing operation is pending reconciliation. Retry later or contact support." }); }
        catch (BillingDataException)
        {
            log.LogWarning("Maxio returned subscriptions that could not be attributed to the requested customer");
            return Results.Problem("Billing provider returned an unexpected response.", statusCode: StatusCodes.Status502BadGateway);
        }
        catch (ApiException<CreateSubscriptionError> ex) when (ex.Error.TryGetErrorListResponseModel(out var validation))
        {
            log.LogWarning("Maxio rejected a subscription request with status {StatusCode}", (int)ex.StatusCode);
            return Results.UnprocessableEntity(new { errors = validation.Errors });
        }
        catch (ApiException ex)
        {
            log.LogWarning("Maxio request failed with status {StatusCode}", (int)ex.StatusCode);
            return Results.Problem("Billing provider request failed.", statusCode: StatusCodes.Status502BadGateway);
        }
        catch (SdkException ex)
        {
            log.LogWarning("Maxio request failed: {ErrorType}", ex.GetType().Name);
            return Results.Problem("Billing provider is unavailable; a submitted operation may be pending.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (OperationCanceledException)
        {
            return Results.Problem("Billing request timed out; a submitted operation may be pending.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
