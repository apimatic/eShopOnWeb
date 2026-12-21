using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.DebtManager;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// The one place debt-manager failures become HTTP answers: always a 4xx with a reason, so the shopper's
/// app never sees a bare 500 for something the debt manager could not do.
/// </summary>
internal static class DebtEndpointGuard
{
    public const string Tag = "DebtEndpoints";

    /// <summary>The buyer id the JWT carries (its name claim), as baskets and orders use.</summary>
    public static string? BuyerId(ClaimsPrincipal user) =>
        string.IsNullOrWhiteSpace(user.Identity?.Name) ? null : user.Identity!.Name;

    public static IResult NoIdentity() => Error(StatusCodes.Status401Unauthorized,
        "The access token does not identify a shopper.");

    public static async Task<IResult> RunAsync(ILogger logger, DebtRequest request, Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (DebtManagerException ex)
        {
            logger.LogInformation("Debt request {CorrelationId} for shopper {BuyerId} answered {Status}: {Reason}",
                request.CorrelationId(), request.BuyerId, ex.StatusCode, ex.Reason);
            return Error(ex.StatusCode, ex.Reason);
        }
        catch (SpinwheelFailure ex)
        {
            var mapped = DebtManagerException.From(ex);
            return Error(mapped.StatusCode, mapped.Reason);
        }
        catch (OperationCanceledException) when (request.RequestAborted.IsCancellationRequested)
        {
            throw; // the shopper's app hung up; nobody is waiting for an answer
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Debt request {CorrelationId} for shopper {BuyerId} failed unexpectedly.",
                request.CorrelationId(), request.BuyerId);
            return Error(StatusCodes.Status424FailedDependency,
                "The debt manager could not complete the request right now. Try again shortly.");
        }
    }

    public static IResult Error(int statusCode, string reason) =>
        Results.Json(new DebtErrorResponse { StatusCode = statusCode, Reason = reason }, statusCode: statusCode);
}
