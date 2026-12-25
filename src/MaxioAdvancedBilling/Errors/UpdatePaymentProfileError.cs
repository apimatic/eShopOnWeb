using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models;

namespace MaxioAdvancedBilling.Errors;

public sealed class UpdatePaymentProfileError : ApiError
{
    private readonly Optional<ErrorStringMapResponseModel> _errorStringMapResponseModelValue;

    private readonly Optional<RawError> _noContentValue;

    private UpdatePaymentProfileError(Optional<ErrorStringMapResponseModel> errorStringMapResponseModelValue,
        Optional<RawError> noContentValue,
        Optional<RawError> fallback) : base(fallback)
    {
        _errorStringMapResponseModelValue = errorStringMapResponseModelValue;
        _noContentValue = noContentValue;
    }

    private static UpdatePaymentProfileError AsErrorStringMapResponseModel(ErrorStringMapResponseModel value) =>
        new(Optional<ErrorStringMapResponseModel>.Some(value), default, default);

    private static UpdatePaymentProfileError AsNoContent(RawError value) =>
        new(default, Optional<RawError>.Some(value), default);

    private static UpdatePaymentProfileError AsFallback(RawError value) =>
        new(default, default, Optional<RawError>.Some(value));

    public bool TryGetErrorStringMapResponseModel([NotNullWhen(true)] out ErrorStringMapResponseModel? value) =>
        _errorStringMapResponseModelValue.TryGetValue(out value);

    public bool TryGetNoContent([NotNullWhen(true)] out RawError? value) => _noContentValue.TryGetValue(out value);

    public TResult Match<TResult>(Func<ErrorStringMapResponseModel, TResult> onErrorStringMapResponseModel,
        Func<RawError, TResult> onNoContent,
        Func<RawError, TResult> otherwise) =>
        this switch
        {
            _ when TryGetErrorStringMapResponseModel(
                out var errorStringMapResponseModelValue) => onErrorStringMapResponseModel(
                errorStringMapResponseModelValue),
            _ when TryGetNoContent(out var noContentValue) => onNoContent(noContentValue),
            _ when TryGetRawError(out var fallback) => otherwise(fallback),
            _ => throw new InvalidOperationException($"{nameof(UpdatePaymentProfileError)} holds no value.")
        };

    public void Match(Action<ErrorStringMapResponseModel> onErrorStringMapResponseModel,
        Action<RawError> onNoContent,
        Action<RawError> otherwise)
    {
        if (TryGetErrorStringMapResponseModel(out var errorStringMapResponseModelValue)) onErrorStringMapResponseModel(
            errorStringMapResponseModelValue);
        else if (TryGetNoContent(out var noContentValue)) onNoContent(noContentValue);
        else if (TryGetRawError(out var fallback)) otherwise(fallback);
        else throw new InvalidOperationException($"{nameof(UpdatePaymentProfileError)} holds no value.");
    }

    private static Task<UpdatePaymentProfileError> Create(FailedResponse response) =>
        response.StatusCode switch
        {
            404 => response.RawBody().As(AsNoContent),
            422 => response.Json<ErrorStringMapResponseModel>().As(AsErrorStringMapResponseModel),
            _ => response.RawBody().As(AsFallback)
        };

    internal static ApiErrorResponse<UpdatePaymentProfileError> Response { get; } = new(Create);
}
