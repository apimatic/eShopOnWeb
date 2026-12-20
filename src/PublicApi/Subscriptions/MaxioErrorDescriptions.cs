using System;
using System.Linq;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Reads provider error bodies through the operation's generated accessors. Details are for
/// application logs only; the API boundary returns caller-safe messages.
/// </summary>
public static class MaxioErrorDescriptions
{
    public static string Describe(ApiException<CreateSubscriptionError> ex) =>
        ex.Error.Match(
            onErrorListResponseModel: model => string.Join("; ", model.Errors),
            otherwise: Describe);

    public static string Describe(ApiException<CreateCustomerError> ex) =>
        ex.Error.Match(
            onCustomerErrorResponseModel: model => Describe(model.Errors),
            otherwise: Describe);

    public static string Describe(ApiException<ListProductsForProductFamilyError> ex) =>
        ex.Error.Match(
            onString: text => text,
            otherwise: Describe);

    public static string Describe(ApiException<FindSubscriptionError> ex) =>
        ex.Error.Match(
            onNoContent: raw => Describe(raw),
            otherwise: Describe);

    public static string Describe(ApiException<RawError> ex) => Describe(ex.Error);

    public static string Describe(RawError raw) => Truncate(raw.ReadAsString());

    private static string Describe(ErrorsCustomerErrorResponse? errors) =>
        errors is null
            ? "The provider did not include an error detail."
            : errors.Match(
                onCustomerError: model => Truncate(model.Customer),
                onListOfString: messages => string.Join("; ", messages),
                otherwise: element => Truncate(element.ToString()));

    private static string Truncate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "The provider did not include an error detail.";
        return text.Length <= 500 ? text : text[..500] + "...";
    }
}
