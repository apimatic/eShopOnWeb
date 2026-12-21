using System.Collections.Generic;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Services.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maps Maxio API failures onto appropriate HTTP results for the subscription endpoints.
/// </summary>
internal static class MaxioEndpointHelper
{
    public static IResult MapMaxioError(MaxioApiException exception)
    {
        return exception.StatusCode switch
        {
            HttpStatusCode.UnprocessableEntity => Results.ValidationProblem(
                ToValidationDictionary(exception.Errors),
                detail: exception.Message),
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => Results.Problem(
                statusCode: StatusCodes.Status502BadGateway,
                title: "Billing provider error",
                detail: "The Maxio API rejected the configured credentials. Check the Maxio:ApiKey setting."),
            HttpStatusCode.NotFound => Results.Problem(
                statusCode: StatusCodes.Status502BadGateway,
                title: "Billing provider error",
                detail: "The Maxio API reported a missing resource (check Maxio:Subdomain / Maxio:ProductFamilyHandle)."),
            _ => Results.Problem(
                statusCode: StatusCodes.Status502BadGateway,
                title: "Billing provider error",
                detail: exception.Message)
        };
    }

    private static Dictionary<string, string[]> ToValidationDictionary(IReadOnlyDictionary<string, string[]> errors)
    {
        var dictionary = new Dictionary<string, string[]>();
        foreach (var error in errors)
        {
            dictionary[error.Key] = error.Value;
        }

        return dictionary;
    }
}