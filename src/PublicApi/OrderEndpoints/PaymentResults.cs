using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public static class PaymentResults
{
    /// <summary>The caller's identity from the JWT (the user name, which is also the order's BuyerId).</summary>
    public static string BuyerId(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } name
            ? name
            : throw new PaymentValidationException("The token does not identify a user.");

    /// <summary>Maps the outcome of a payment action onto the HTTP status the caller sees.</summary>
    public static IResult ForOutcome(PaymentActionOutcome outcome, object body, int successStatus = StatusCodes.Status200OK) => outcome switch
    {
        PaymentActionOutcome.Succeeded => Results.Json(body, statusCode: successStatus),
        PaymentActionOutcome.AlreadyDone => Results.Ok(body),
        PaymentActionOutcome.Pending => Results.Json(body, statusCode: successStatus == StatusCodes.Status201Created ? successStatus : StatusCodes.Status202Accepted),
        PaymentActionOutcome.OutcomeUnknown => Results.Json(body, statusCode: StatusCodes.Status202Accepted),
        PaymentActionOutcome.Declined => Results.Json(body, statusCode: StatusCodes.Status402PaymentRequired),
        PaymentActionOutcome.PayerActionRequired => Results.Json(body, statusCode: StatusCodes.Status422UnprocessableEntity),
        _ => Results.Json(body, statusCode: StatusCodes.Status500InternalServerError),
    };
}
