using System.Collections.Generic;
using System.Text.Json;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// The outcome of a Maxio API call: the status code, the parsed JSON body (when the response
/// was JSON) and the error messages parsed from the response.
/// </summary>
public class MaxioHttpResponse
{
    public MaxioHttpResponse(int statusCode, JsonElement? body, IReadOnlyList<string> errors)
    {
        StatusCode = statusCode;
        Body = body;
        Errors = errors;
    }

    public int StatusCode { get; }

    /// <summary>The parsed JSON body, or null when the response had no (or non-JSON) body.</summary>
    public JsonElement? Body { get; }

    /// <summary>Error messages parsed from the response, when the response carried any.</summary>
    public IReadOnlyList<string> Errors { get; }

    public bool IsSuccess => StatusCode is >= 200 and < 300;

    public bool IsNotFound => StatusCode == 404;

    /// <summary>Maxio uses 409 to signal a duplicate-prevention (uniqueness_token) rejection.</summary>
    public bool IsConflict => StatusCode == 409;

    /// <summary>Maxio uses 422 for validation failures and blocked requests.</summary>
    public bool IsUnprocessable => StatusCode == 422;
}