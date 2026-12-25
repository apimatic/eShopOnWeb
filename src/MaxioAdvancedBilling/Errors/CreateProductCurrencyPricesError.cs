using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models;

namespace MaxioAdvancedBilling.Errors;

public sealed class CreateProductCurrencyPricesError : ApiError
{
    private readonly Optional<ErrorArrayMapResponseModel> _errorArrayMapResponseModelValue;

    private CreateProductCurrencyPricesError(Optional<ErrorArrayMapResponseModel> errorArrayMapResponseModelValue,
        Optional<RawError> fallback) : base(fallback)
    {
        _errorArrayMapResponseModelValue = errorArrayMapResponseModelValue;
    }

    private static CreateProductCurrencyPricesError AsErrorArrayMapResponseModel(ErrorArrayMapResponseModel value) =>
        new(Optional<ErrorArrayMapResponseModel>.Some(value), default);

    private static CreateProductCurrencyPricesError AsFallback(RawError value) =>
        new(default, Optional<RawError>.Some(value));

    public bool TryGetErrorArrayMapResponseModel([NotNullWhen(true)] out ErrorArrayMapResponseModel? value) =>
        _errorArrayMapResponseModelValue.TryGetValue(out value);

    public TResult Match<TResult>(Func<ErrorArrayMapResponseModel, TResult> onErrorArrayMapResponseModel,
        Func<RawError, TResult> otherwise) =>
        this switch
        {
            _ when TryGetErrorArrayMapResponseModel(
                out var errorArrayMapResponseModelValue) => onErrorArrayMapResponseModel(
                errorArrayMapResponseModelValue),
            _ when TryGetRawError(out var fallback) => otherwise(fallback),
            _ => throw new InvalidOperationException($"{nameof(CreateProductCurrencyPricesError)} holds no value.")
        };

    public void Match(Action<ErrorArrayMapResponseModel> onErrorArrayMapResponseModel, Action<RawError> otherwise)
    {
        if (TryGetErrorArrayMapResponseModel(out var errorArrayMapResponseModelValue)) onErrorArrayMapResponseModel(
            errorArrayMapResponseModelValue);
        else if (TryGetRawError(out var fallback)) otherwise(fallback);
        else throw new InvalidOperationException($"{nameof(CreateProductCurrencyPricesError)} holds no value.");
    }

    private static Task<CreateProductCurrencyPricesError> Create(FailedResponse response) =>
        response.StatusCode switch
        {
            422 => response.Json<ErrorArrayMapResponseModel>().As(AsErrorArrayMapResponseModel),
            _ => response.RawBody().As(AsFallback)
        };

    internal static ApiErrorResponse<CreateProductCurrencyPricesError> Response { get; } = new(Create);
}
