using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models;

namespace MaxioAdvancedBilling.Errors;

public sealed class UpdateInvoiceError : ApiError
{
    private readonly Optional<ErrorArrayMapResponseModel> _errorArrayMapResponseModelValue;

    private readonly Optional<ErrorListResponseModel> _errorListResponseModelValue;

    private UpdateInvoiceError(Optional<ErrorArrayMapResponseModel> errorArrayMapResponseModelValue,
        Optional<ErrorListResponseModel> errorListResponseModelValue,
        Optional<RawError> fallback) : base(fallback)
    {
        _errorArrayMapResponseModelValue = errorArrayMapResponseModelValue;
        _errorListResponseModelValue = errorListResponseModelValue;
    }

    private static UpdateInvoiceError AsErrorArrayMapResponseModel(ErrorArrayMapResponseModel value) =>
        new(Optional<ErrorArrayMapResponseModel>.Some(value), default, default);

    private static UpdateInvoiceError AsErrorListResponseModel(ErrorListResponseModel value) =>
        new(default, Optional<ErrorListResponseModel>.Some(value), default);

    private static UpdateInvoiceError AsFallback(RawError value) =>
        new(default, default, Optional<RawError>.Some(value));

    public bool TryGetErrorArrayMapResponseModel([NotNullWhen(true)] out ErrorArrayMapResponseModel? value) =>
        _errorArrayMapResponseModelValue.TryGetValue(out value);

    public bool TryGetErrorListResponseModel([NotNullWhen(true)] out ErrorListResponseModel? value) =>
        _errorListResponseModelValue.TryGetValue(out value);

    public TResult Match<TResult>(Func<ErrorArrayMapResponseModel, TResult> onErrorArrayMapResponseModel,
        Func<ErrorListResponseModel, TResult> onErrorListResponseModel,
        Func<RawError, TResult> otherwise) =>
        this switch
        {
            _ when TryGetErrorArrayMapResponseModel(
                out var errorArrayMapResponseModelValue) => onErrorArrayMapResponseModel(
                errorArrayMapResponseModelValue),
            _ when TryGetErrorListResponseModel(out var errorListResponseModelValue) => onErrorListResponseModel(
                errorListResponseModelValue),
            _ when TryGetRawError(out var fallback) => otherwise(fallback),
            _ => throw new InvalidOperationException($"{nameof(UpdateInvoiceError)} holds no value.")
        };

    public void Match(Action<ErrorArrayMapResponseModel> onErrorArrayMapResponseModel,
        Action<ErrorListResponseModel> onErrorListResponseModel,
        Action<RawError> otherwise)
    {
        if (TryGetErrorArrayMapResponseModel(out var errorArrayMapResponseModelValue)) onErrorArrayMapResponseModel(
            errorArrayMapResponseModelValue);
        else if (TryGetErrorListResponseModel(out var errorListResponseModelValue)) onErrorListResponseModel(
            errorListResponseModelValue);
        else if (TryGetRawError(out var fallback)) otherwise(fallback);
        else throw new InvalidOperationException($"{nameof(UpdateInvoiceError)} holds no value.");
    }

    private static Task<UpdateInvoiceError> Create(FailedResponse response) =>
        response.StatusCode switch
        {
            404 => response.Json<ErrorListResponseModel>().As(AsErrorListResponseModel),
            422 => response.Json<ErrorArrayMapResponseModel>().As(AsErrorArrayMapResponseModel),
            _ => response.RawBody().As(AsFallback)
        };

    internal static ApiErrorResponse<UpdateInvoiceError> Response { get; } = new(Create);
}
