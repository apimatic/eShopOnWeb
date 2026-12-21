using System;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Spinwheel;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>Base for debt manager requests: who is asking, and the token that ends when they stop waiting.</summary>
public abstract class DebtRequestBase : BaseRequest
{
    protected DebtRequestBase(string buyerId, CancellationToken cancellationToken)
    {
        BuyerId = buyerId;
        CancellationToken = cancellationToken;
    }

    public string BuyerId { get; }
    public CancellationToken CancellationToken { get; }
}

/// <summary>Shared plumbing for the debt endpoints: identity, body parsing and turning failures into 4xx answers with a reason.</summary>
public static class DebtEndpointSupport
{
    public const string Tag = "DebtEndpoints";

    private static readonly JsonSerializerOptions BodyOptions = new(JsonSerializerDefaults.Web);

    /// <summary>The shopper's identity from the JWT: the same name claim baskets and orders are keyed by.</summary>
    public static string? BuyerId(ClaimsPrincipal user) =>
        user.Identity is { IsAuthenticated: true, Name: { Length: > 0 } name } ? name : null;

    public static IResult Unauthorized() =>
        Error(StatusCodes.Status401Unauthorized, "Sign in first: the request carries no shopper identity.");

    public static IResult Error(int statusCode, string reason) =>
        Results.Json(new DebtErrorResponse(statusCode, reason), statusCode: statusCode);

    public static async Task<IResult> RunAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (DebtManagerException ex)
        {
            return Error(ex.StatusCode, ex.Reason);
        }
        catch (BodyException ex)
        {
            return Error(StatusCodes.Status400BadRequest, ex.Message);
        }
        catch (SpinwheelException ex)
        {
            return ex.StatusCode switch
            {
                404 => Error(StatusCodes.Status404NotFound, $"Spinwheel: {ex.Reason}"),
                429 => Error(StatusCodes.Status429TooManyRequests, "Spinwheel is limiting requests right now. Try again shortly."),
                _ when ex.IsRejection => Error(StatusCodes.Status422UnprocessableEntity, $"Spinwheel rejected the request: {ex.Reason}"),
                _ => Error(StatusCodes.Status424FailedDependency, $"Spinwheel could not carry out the request: {ex.Reason}")
            };
        }
    }

    /// <summary>Reads a JSON body, failing with a 400 and a reason when it is missing or malformed.</summary>
    public static async Task<JsonDocument> ReadJsonAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentLength == 0)
        {
            throw new BodyException("The request body is missing; send JSON.");
        }

        try
        {
            return await JsonDocument.ParseAsync(request.Body, cancellationToken: cancellationToken);
        }
        catch (JsonException)
        {
            throw new BodyException("The request body is not valid JSON.");
        }
    }

    public static T Deserialize<T>(JsonElement element) where T : class
    {
        try
        {
            return element.Deserialize<T>(BodyOptions) ?? throw new BodyException("The request body is empty.");
        }
        catch (JsonException ex)
        {
            var where = string.IsNullOrEmpty(ex.Path) || ex.Path == "$" ? string.Empty : $" at {ex.Path}";
            throw new BodyException($"The request body has a value of the wrong type{where}.");
        }
    }

    public static async Task<T> ReadBodyAsync<T>(HttpRequest request, CancellationToken cancellationToken) where T : class
    {
        using var document = await ReadJsonAsync(request, cancellationToken);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new BodyException("The request body must be a JSON object.");
        }

        return Deserialize<T>(document.RootElement);
    }

    public sealed class BodyException : Exception
    {
        public BodyException(string reason) : base(reason) { }
    }
}
