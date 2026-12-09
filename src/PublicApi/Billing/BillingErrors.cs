using System.Linq;
using System.Text.Json;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Reads the provider's reason out of each typed error body (read inside the operation's own catch).</summary>
internal static class BillingErrors
{
    private static string Raw(ApiError e) => e.TryGetRawError(out var r) ? Trim(r.ReadAsString()) : "The billing system refused the request.";

    private static string Trim(string s) => s.Length > 500 ? s[..500] : s;

    private static string List(ErrorListResponse1 b) => string.Join("; ", b.Errors);

    public static string Describe(CreateProductError e) => e.TryGetErrorListResponse1(out var b) ? List(b) : Raw(e);
    public static string Describe(CreateProductFamilyError e) => e.TryGetErrorListResponse1(out var b) ? List(b) : Raw(e);
    public static string Describe(CreateSubscriptionError e) => e.TryGetErrorListResponse1(out var b) ? List(b) : Raw(e);
    public static string Describe(UpdateSubscriptionError e) => e.TryGetErrorListResponse1(out var b) ? List(b) : Raw(e);
    public static string Describe(PauseSubscriptionError e) => e.TryGetErrorListResponse1(out var b) ? List(b) : Raw(e);
    public static string Describe(ResumeSubscriptionError e) => e.TryGetErrorListResponse1(out var b) ? List(b) : Raw(e);
    public static string Describe(ReactivateSubscriptionError e) => e.TryGetErrorListResponse1(out var b) ? List(b) : Raw(e);
    public static string Describe(CreateCustomerError e) =>
        e.TryGetCustomerErrorResponse1(out var b) ? Trim(JsonSerializer.Serialize(b.Errors)) : Raw(e);
    public static string Describe(CreateProductCurrencyPricesError e) =>
        e.TryGetErrorArrayMapResponse1(out var b) ? Trim(JsonSerializer.Serialize(b.Errors)) : Raw(e);
    public static string Describe(FindSubscriptionError e) =>
        e.TryGetNoContent(out _) ? "Subscription not found." : Raw(e);
    public static string Describe(CancelSubscriptionError e)
    {
        if (e.TryGetNoContent(out _)) return "Subscription not found.";
        if (e.TryGetCancelSubscriptionErrorResponse(out var b))
        {
            if (b.TryGetErrorListResponse1(out var l)) return List(l);
            if (b.TryGetSingleErrorResponse1(out var s)) return Trim(JsonSerializer.Serialize(s));
        }
        return Raw(e);
    }
}
