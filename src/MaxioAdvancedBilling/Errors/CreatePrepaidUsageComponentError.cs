using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models;

namespace MaxioAdvancedBilling.Errors;

public sealed class CreatePrepaidUsageComponentError : ApiError
{
    private readonly Optional<ErrorListResponseModel> _errorListResponseModelValue;

    private readonly Optional<RawError> _noContentValue;

    private CreatePrepaidUsageComponentError(Optional<ErrorListResponseModel> errorListResponseModelValue,
        Optional<RawError> noContentValue,
        Optional<RawError> fallback) : base(fallback)
    {
        _errorListResponseModelValue = errorListResponseModelValue;
        _noContentValue = noContentValue;
    }

    private static CreatePrepaidUsageComponentError AsErrorListResponseModel(ErrorListResponseModel value) =>
        new(Optional<ErrorListResponseModel>.Some(value), default, default);

    private static CreatePrepaidUsageComponentError AsNoContent(RawError value) =>
        new(default, Optional<RawError>.Some(value), default);

    private static CreatePrepaidUsageComponentError AsFallback(RawError value) =>
        new(default, default, Optional<RawError>.Some(value));

    public bool TryGetErrorListResponseModel([NotNullWhen(true)] out ErrorListResponseModel? value) =>
        _errorListResponseModelValue.TryGetValue(out value);

    public bool TryGetNoContent([NotNullWhen(true)] out RawError? value) => _noContentValue.TryGetValue(out value);

    public TResult Match<TResult>(Func<ErrorListResponseModel, TResult> onErrorListResponseModel,
        Func<RawError, TResult> onNoContent,
        Func<RawError, TResult> otherwise) =>
        this switch
        {
            _ when TryGetErrorListResponseModel(out var errorListResponseModelValue) => onErrorListResponseModel(
                errorListResponseModelValue),
            _ when TryGetNoContent(out var noContentValue) => onNoContent(noContentValue),
            _ when TryGetRawError(out var fallback) => otherwise(fallback),
            _ => throw new InvalidOperationException($"{nameof(CreatePrepaidUsageComponentError)} holds no value.")
        };

    public void Match(Action<ErrorListResponseModel> onErrorListResponseModel,
        Action<RawError> onNoContent,
        Action<RawError> otherwise)
    {
        if (TryGetErrorListResponseModel(out var errorListResponseModelValue)) onErrorListResponseModel(
            errorListResponseModelValue);
        else if (TryGetNoContent(out var noContentValue)) onNoContent(noContentValue);
        else if (TryGetRawError(out var fallback)) otherwise(fallback);
        else throw new InvalidOperationException($"{nameof(CreatePrepaidUsageComponentError)} holds no value.");
    }

    private static Task<CreatePrepaidUsageComponentError> Create(FailedResponse response) =>
        response.StatusCode switch
        {
            404 => response.RawBody().As(AsNoContent),
            422 => response.Json<ErrorListResponseModel>().As(AsErrorListResponseModel),
            _ => response.RawBody().As(AsFallback)
        };

    internal static ApiErrorResponse<CreatePrepaidUsageComponentError> Response { get; } = new(Create);
}
