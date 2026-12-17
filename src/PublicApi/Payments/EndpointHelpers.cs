using System.Linq;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class EndpointHelpers
{
    public static string GetCallerId(HttpContext? context)
    {
        var user = context?.User;
        if (user?.Identity?.IsAuthenticated != true)
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "Authentication is required.");
        }

        var identity = user.FindFirst(ClaimTypes.Name)?.Value
            ?? user.FindFirst("name")?.Value
            ?? user.FindFirst("unique_name")?.Value
            ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? user.Identity.Name;

        if (string.IsNullOrWhiteSpace(identity))
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "The access token does not contain a user identity.");
        }

        return identity;
    }

    public static bool IsAdmin(ClaimsPrincipal? user)
    {
        if (user is null)
        {
            return false;
        }

        return user.IsInRole(BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS) ||
               user.Claims.Any(c => c.Type == ClaimTypes.Role &&
                                    string.Equals(c.Value, BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, System.StringComparison.Ordinal));
    }

    public static IResult Error(PaymentOperationException exception)
    {
        return Results.Json(
            new PaymentErrorResponse
            {
                StatusCode = exception.StatusCode,
                Error = exception.Code,
                Code = exception.Code,
                Message = exception.Message
            },
            statusCode: exception.StatusCode);
    }
}

public class PaymentErrorResponse
{
    [JsonPropertyName("statusCode")]
    public int StatusCode { get; set; }

    [JsonPropertyName("error")]
    public string Error { get; set; } = string.Empty;

    [JsonPropertyName("code")]
    public string Code { get; set; } = string.Empty;

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;
}
