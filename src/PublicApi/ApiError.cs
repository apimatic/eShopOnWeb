using BlazorShared.Models;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi;

/// <summary>
/// Produces error responses in the same JSON shape the exception middleware writes
/// (<see cref="ErrorDetails"/>), so API clients see one error contract.
/// </summary>
public static class ApiError
{
    public static IResult Result(int statusCode, string message)
    {
        var body = new ErrorDetails { StatusCode = statusCode, Message = message }.ToString();
        return Results.Content(body, "application/json", statusCode: statusCode);
    }
}
