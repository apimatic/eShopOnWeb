using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models;

namespace MaxioAdvancedBilling.Errors;

public sealed class CreateOrUpdateCouponCurrencyPricesError : ApiError
{
    private readonly Optional<ErrorStringMapResponseModel> _errorStringMapResponseModelValue;

    private CreateOrUpdateCouponCurrencyPricesError(Optional<ErrorStringMapResponseModel> errorStringMapResponseModelValue,
        Optional<RawError> fallback) : base(fallback)
    {
        _errorStringMapResponseModelValue = errorStringMapResponseModelValue;
    }

    private static CreateOrUpdateCouponCurrencyPricesError AsErrorStringMapResponseModel(ErrorStringMapResponseModel value) =>
        new(Optional<ErrorStringMapResponseModel>.Some(value), default);

    private static CreateOrUpdateCouponCurrencyPricesError AsFallback(RawError value) =>
        new(default, Optional<RawError>.Some(value));

    public bool TryGetErrorStringMapResponseModel([NotNullWhen(true)] out ErrorStringMapResponseModel? value) =>
        _errorStringMapResponseModelValue.TryGetValue(out value);

    public TResult Match<TResult>(Func<ErrorStringMapResponseModel, TResult> onErrorStringMapResponseModel,
        Func<RawError, TResult> otherwise) =>
        this switch
        {
            _ when TryGetErrorStringMapResponseModel(
                out var errorStringMapResponseModelValue) => onErrorStringMapResponseModel(
                errorStringMapResponseModelValue),
            _ when TryGetRawError(out var fallback) => otherwise(fallback),
            _ => throw new InvalidOperationException(
                $"{nameof(CreateOrUpdateCouponCurrencyPricesError)} holds no value.")
        };

    public void Match(Action<ErrorStringMapResponseModel> onErrorStringMapResponseModel, Action<RawError> otherwise)
    {
        if (TryGetErrorStringMapResponseModel(out var errorStringMapResponseModelValue)) onErrorStringMapResponseModel(
            errorStringMapResponseModelValue);
        else if (TryGetRawError(out var fallback)) otherwise(fallback);
        else throw new InvalidOperationException($"{nameof(CreateOrUpdateCouponCurrencyPricesError)} holds no value.");
    }

    private static Task<CreateOrUpdateCouponCurrencyPricesError> Create(FailedResponse response) =>
        response.StatusCode switch
        {
            422 => response.Json<ErrorStringMapResponseModel>().As(AsErrorStringMapResponseModel),
            _ => response.RawBody().As(AsFallback)
        };

    internal static ApiErrorResponse<CreateOrUpdateCouponCurrencyPricesError> Response { get; } = new(Create);
}
