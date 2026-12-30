using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointHelper
{
    /// <summary>
    /// Resolves the caller from the JWT (ClaimTypes.Name = identity user name) and runs the handler,
    /// translating failures into the status the shopper can act on.
    /// </summary>
    public static async Task<IResult> RunAsync(HttpContext http, Func<Subscriber, Task<IResult>> handler)
    {
        var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("SubscriptionEndpoints");
        try
        {
            var name = http.User.FindFirst(ClaimTypes.Name)?.Value;
            if (string.IsNullOrWhiteSpace(name))
                return Results.Unauthorized();

            var users = http.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await users.FindByNameAsync(name);
            if (user is null)
                return Results.Unauthorized();

            var email = string.IsNullOrWhiteSpace(user.Email) ? name : user.Email!;
            return await handler(new Subscriber(name, email));
        }
        catch (SubscriptionException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: ex.StatusCode);
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
            return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected subscription failure.");
            return Results.Problem(detail: "Unexpected error.", statusCode: 500);
        }
    }
}
