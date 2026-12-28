using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PaymentHttp
{
    public const string Scheme = Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public static string ShopperId(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name ?? throw new PaymentRuleException(401, "Caller identity missing from token.");

    private static IResult Error(int status, string message, string? issue = null, string? debugId = null) =>
        Results.Json(new { statusCode = status, message, issue, paypalDebugId = debugId }, statusCode: status);

    /// <summary>One mapping from failure kind to HTTP outcome, used by every payment endpoint.</summary>
    public static async Task<IResult> Run(ILogger log, Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (PaymentRuleException ex) { return Error(ex.Status, ex.Message); }
        catch (PayPalException ex)
        {
            return ex.Kind switch
            {
                PayPalFailure.Rejected => Error(422, ex.Message, ex.Issue, ex.DebugId),
                PayPalFailure.Conflict => Error(409, ex.Message, ex.Issue, ex.DebugId),
                PayPalFailure.NotFound => Error(404, ex.Message, ex.Issue, ex.DebugId),
                PayPalFailure.UnknownOutcome => Error(503, "The outcome at PayPal is unknown. Repeat the same request: it is safe and will settle against PayPal's record.", ex.Issue, ex.DebugId),
                _ => Error(502, "The payment provider is unavailable. Try again shortly.", ex.Issue, ex.DebugId),
            };
        }
    }
}
