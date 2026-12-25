using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models;

namespace MaxioAdvancedBilling.Errors;

public sealed class ReopenInvoiceError : ApiError
{
    private readonly Optional<ErrorListResponseModel> _errorListResponseModelValue;

    private readonly Optional<object?> _objectValue;

    private ReopenInvoiceError(Optional<ErrorListResponseModel> errorListResponseModelValue,
        Optional<object?> objectValue,
        Optional<RawError> fallback) : base(fallback)
    {
        _errorListResponseModelValue = errorListResponseModelValue;
        _objectValue = objectValue;
    }

    private static ReopenInvoiceError AsErrorListResponseModel(ErrorListResponseModel value) =>
        new(Optional<ErrorListResponseModel>.Some(value), default, default);

    private static ReopenInvoiceError AsObject(object? value) => new(default, Optional<object?>.Some(value), default);

    private static ReopenInvoiceError AsFallback(RawError value) =>
        new(default, default, Optional<RawError>.Some(value));

    public bool TryGetErrorListResponseModel([NotNullWhen(true)] out ErrorListResponseModel? value) =>
        _errorListResponseModelValue.TryGetValue(out value);

    public bool TryGetObject(out object? value) => _objectValue.TryGetValue(out value);

    public TResult Match<TResult>(Func<ErrorListResponseModel, TResult> onErrorListResponseModel,
        Func<object?, TResult> onObject,
        Func<RawError, TResult> otherwise) =>
        this switch
        {
            _ when TryGetErrorListResponseModel(out var errorListResponseModelValue) => onErrorListResponseModel(
                errorListResponseModelValue),
            _ when TryGetObject(out var objectValue) => onObject(objectValue),
            _ when TryGetRawError(out var fallback) => otherwise(fallback),
            _ => throw new InvalidOperationException($"{nameof(ReopenInvoiceError)} holds no value.")
        };

    public void Match(Action<ErrorListResponseModel> onErrorListResponseModel,
        Action<object?> onObject,
        Action<RawError> otherwise)
    {
        if (TryGetErrorListResponseModel(out var errorListResponseModelValue)) onErrorListResponseModel(
            errorListResponseModelValue);
        else if (TryGetObject(out var objectValue)) onObject(objectValue);
        else if (TryGetRawError(out var fallback)) otherwise(fallback);
        else throw new InvalidOperationException($"{nameof(ReopenInvoiceError)} holds no value.");
    }

    private static Task<ReopenInvoiceError> Create(FailedResponse response) =>
        response.StatusCode switch
        {
            404 => response.Json<object?>().As(AsObject),
            422 => response.Json<ErrorListResponseModel>().As(AsErrorListResponseModel),
            _ => response.RawBody().As(AsFallback)
        };

    internal static ApiErrorResponse<ReopenInvoiceError> Response { get; } = new(Create);
}
