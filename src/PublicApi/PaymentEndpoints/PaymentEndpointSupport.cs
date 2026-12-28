using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public sealed record PaymentProblem(string Error, string Message, string? ProviderDebugId, IReadOnlyList<string> Issues, bool OutcomeUnknown);

internal static class PaymentEndpointSupport
{
    public const string Tag = "PaymentEndpoints";

    /// <summary>The shopper's identity comes from the token only (the name claim the app's token service issues).</summary>
    public static string Buyer(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } name ? name : throw new PaymentException(401, "unauthenticated", "The token carries no user name.");

    /// <summary>One boundary, one mapping from payment failures to HTTP results — the same for every endpoint.</summary>
    public static async Task<IResult> RunAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (PaymentException ex)
        {
            return Results.Json(new PaymentProblem(ex.Code, ex.Message, ex.DebugId, ex.Issues, ex.OutcomeUnknown), statusCode: ex.HttpStatus);
        }
    }
}
