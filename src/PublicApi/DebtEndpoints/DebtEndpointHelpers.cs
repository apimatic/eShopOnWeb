using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Spinwheel;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>Shared helpers for the debt-manager endpoints.</summary>
internal static class DebtEndpointHelpers
{
    /// <summary>The caller's identity from the validated JWT (the <see cref="ClaimTypes.Name"/> claim).</summary>
    public static string? GetCallerId(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name;

    /// <summary>Turn a <see cref="SpinwheelException"/> into its caller-facing answer.</summary>
    public static IResult ToResult(this SpinwheelException ex) =>
        Results.Json(new DebtErrorResponse { Reason = ex.Reason }, statusCode: ex.StatusCode);

    public static BillingAddressInput? ToInput(this BillingAddressRequest? address) =>
        address is null
            ? null
            : new BillingAddressInput
            {
                Line1 = address.Line1,
                Line2 = address.Line2,
                City = address.City,
                State = address.State,
                Zip = address.Zip,
            };
}
