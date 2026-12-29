using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.PayPal;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>One place where business refusals and PayPal failures become HTTP answers.</summary>
public static class PaymentEndpointSupport
{
    public const string Scheme = Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme;

    public static string? UserName(ClaimsPrincipal user) => user.Identity?.Name;

    public static async Task<IResult> RunAsync(ClaimsPrincipal? user, ILogger logger, Func<string, Task<IResult>> action)
    {
        var name = user is null ? null : UserName(user);
        if (string.IsNullOrWhiteSpace(name)) return Results.Unauthorized();
        return await RunAsync(logger, () => action(name));
    }

    public static async Task<IResult> RunAsync(ILogger logger, Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (PaymentApiException ex)
        {
            return Problem(ex.Status, ex.Message, ex.Code);
        }
        catch (PayPalException ex)
        {
            var mapped = PaymentService.Translate(ex);
            return Problem(mapped.Status, mapped.Message, mapped.Code);
        }
        catch (OperationCanceledException)
        {
            return Results.StatusCode(499);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected failure handling a payment request");
            return Problem(500, "An unexpected error occurred.", null);
        }
    }

    private static IResult Problem(int status, string message, string? code) =>
        Results.Json(new Dictionary<string, object?> { ["statusCode"] = status, ["message"] = message, ["code"] = code }, statusCode: status);
}
