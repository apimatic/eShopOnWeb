using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models;

namespace MaxioAdvancedBilling.Errors;

public sealed class ValidateCouponError : ApiError
{
    private readonly Optional<SingleStringErrorResponseModel> _singleStringErrorResponseModelValue;

    private ValidateCouponError(Optional<SingleStringErrorResponseModel> singleStringErrorResponseModelValue,
        Optional<RawError> fallback) : base(fallback)
    {
        _singleStringErrorResponseModelValue = singleStringErrorResponseModelValue;
    }

    private static ValidateCouponError AsSingleStringErrorResponseModel(SingleStringErrorResponseModel value) =>
        new(Optional<SingleStringErrorResponseModel>.Some(value), default);

    private static ValidateCouponError AsFallback(RawError value) => new(default, Optional<RawError>.Some(value));

    public bool TryGetSingleStringErrorResponseModel([NotNullWhen(true)] out SingleStringErrorResponseModel? value) =>
        _singleStringErrorResponseModelValue.TryGetValue(out value);

    public TResult Match<TResult>(Func<SingleStringErrorResponseModel, TResult> onSingleStringErrorResponseModel,
        Func<RawError, TResult> otherwise) =>
        this switch
        {
            _ when TryGetSingleStringErrorResponseModel(
                out var singleStringErrorResponseModelValue) => onSingleStringErrorResponseModel(
                singleStringErrorResponseModelValue),
            _ when TryGetRawError(out var fallback) => otherwise(fallback),
            _ => throw new InvalidOperationException($"{nameof(ValidateCouponError)} holds no value.")
        };

    public void Match(Action<SingleStringErrorResponseModel> onSingleStringErrorResponseModel,
        Action<RawError> otherwise)
    {
        if (TryGetSingleStringErrorResponseModel(
            out var singleStringErrorResponseModelValue)) onSingleStringErrorResponseModel(
            singleStringErrorResponseModelValue);
        else if (TryGetRawError(out var fallback)) otherwise(fallback);
        else throw new InvalidOperationException($"{nameof(ValidateCouponError)} holds no value.");
    }

    private static Task<ValidateCouponError> Create(FailedResponse response) =>
        response.StatusCode switch
        {
            404 => response.Json<SingleStringErrorResponseModel>().As(AsSingleStringErrorResponseModel),
            _ => response.RawBody().As(AsFallback)
        };

    internal static ApiErrorResponse<ValidateCouponError> Response { get; } = new(Create);
}
