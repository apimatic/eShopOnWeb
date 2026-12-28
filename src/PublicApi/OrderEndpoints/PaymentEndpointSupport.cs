using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

internal static class PaymentEndpointSupport
{
    /// <summary>One mapping from failure kind to HTTP outcome, shared by every payment endpoint.</summary>
    public static async Task<IResult> Run(Func<Task<IResult>> action, ILogger logger)
    {
        try { return await action(); }
        catch (PaymentFlowException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: ex.Status);
        }
        catch (OperationCanceledException)
        {
            return Results.Problem(detail: "The operation timed out; it is safe to repeat.", statusCode: 504);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected error in a payment endpoint");
            return Results.Problem(detail: "Unexpected error.", statusCode: 500);
        }
    }
}
