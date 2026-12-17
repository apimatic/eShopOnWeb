using System;
using System.Net.Http;
using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointResults
{
    public static IResult FromException(Exception exception)
    {
        if (exception is SubscriptionPlanNotFoundException planNotFound)
        {
            return Error(400, planNotFound.Message);
        }

        if (exception is MaxioApiException maxioException)
        {
            if (maxioException.StatusCode == 401 || maxioException.StatusCode == 403)
            {
                return Error(502, "The billing provider rejected the configured credentials.");
            }

            if (maxioException.StatusCode == 422)
            {
                return Error(422, maxioException.Message);
            }

            return Error(502, maxioException.Message);
        }

        if (exception is HttpRequestException || exception is TaskCanceledException)
        {
            return Error(503, "The billing provider is currently unavailable.");
        }

        throw exception;
    }

    public static IResult Error(int statusCode, string message)
    {
        return Results.Json(
            new ErrorDetails
            {
                StatusCode = statusCode,
                Message = message
            },
            statusCode: statusCode);
    }

    public static string? GetUserId(this ClaimsPrincipal user)
    {
        if (user.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(user.Identity.Name))
        {
            return user.Identity.Name;
        }

        return user.FindFirstValue(ClaimTypes.Name)
            ?? user.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? user.FindFirstValue("sub");
    }
}
