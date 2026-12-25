using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models;

namespace MaxioAdvancedBilling.Errors;

public sealed class ReadBillingPortalLinkError : ApiError
{
    private readonly Optional<ErrorListResponseModel> _errorListResponseModelValue;

    private readonly Optional<TooManyManagementLinkRequestsErrorReadBillingPortalLink> _tooManyManagementLinkRequestsErrorReadBillingPortalLinkValue;

    private ReadBillingPortalLinkError(Optional<ErrorListResponseModel> errorListResponseModelValue,
        Optional<TooManyManagementLinkRequestsErrorReadBillingPortalLink> tooManyManagementLinkRequestsErrorReadBillingPortalLinkValue,
        Optional<RawError> fallback) : base(fallback)
    {
        _errorListResponseModelValue = errorListResponseModelValue;
        _tooManyManagementLinkRequestsErrorReadBillingPortalLinkValue =
            tooManyManagementLinkRequestsErrorReadBillingPortalLinkValue;
    }

    private static ReadBillingPortalLinkError AsErrorListResponseModel(ErrorListResponseModel value) =>
        new(Optional<ErrorListResponseModel>.Some(value), default, default);

    private static ReadBillingPortalLinkError AsTooManyManagementLinkRequestsErrorReadBillingPortalLink(TooManyManagementLinkRequestsErrorReadBillingPortalLink value) =>
        new(default, Optional<TooManyManagementLinkRequestsErrorReadBillingPortalLink>.Some(value), default);

    private static ReadBillingPortalLinkError AsFallback(RawError value) =>
        new(default, default, Optional<RawError>.Some(value));

    public bool TryGetErrorListResponseModel([NotNullWhen(true)] out ErrorListResponseModel? value) =>
        _errorListResponseModelValue.TryGetValue(out value);

    public bool TryGetTooManyManagementLinkRequestsErrorReadBillingPortalLink([NotNullWhen(true)] out TooManyManagementLinkRequestsErrorReadBillingPortalLink? value) =>
        _tooManyManagementLinkRequestsErrorReadBillingPortalLinkValue.TryGetValue(out value);

    public TResult Match<TResult>(Func<ErrorListResponseModel, TResult> onErrorListResponseModel,
        Func<TooManyManagementLinkRequestsErrorReadBillingPortalLink, TResult> onTooManyManagementLinkRequestsErrorReadBillingPortalLink,
        Func<RawError, TResult> otherwise) =>
        this switch
        {
            _ when TryGetErrorListResponseModel(out var errorListResponseModelValue) => onErrorListResponseModel(
                errorListResponseModelValue),
            _ when TryGetTooManyManagementLinkRequestsErrorReadBillingPortalLink(
                out var tooManyManagementLinkRequestsErrorReadBillingPortalLinkValue) => onTooManyManagementLinkRequestsErrorReadBillingPortalLink(
                tooManyManagementLinkRequestsErrorReadBillingPortalLinkValue),
            _ when TryGetRawError(out var fallback) => otherwise(fallback),
            _ => throw new InvalidOperationException($"{nameof(ReadBillingPortalLinkError)} holds no value.")
        };

    public void Match(Action<ErrorListResponseModel> onErrorListResponseModel,
        Action<TooManyManagementLinkRequestsErrorReadBillingPortalLink> onTooManyManagementLinkRequestsErrorReadBillingPortalLink,
        Action<RawError> otherwise)
    {
        if (TryGetErrorListResponseModel(out var errorListResponseModelValue)) onErrorListResponseModel(
            errorListResponseModelValue);
        else if (TryGetTooManyManagementLinkRequestsErrorReadBillingPortalLink(
            out var tooManyManagementLinkRequestsErrorReadBillingPortalLinkValue)) onTooManyManagementLinkRequestsErrorReadBillingPortalLink(
            tooManyManagementLinkRequestsErrorReadBillingPortalLinkValue);
        else if (TryGetRawError(out var fallback)) otherwise(fallback);
        else throw new InvalidOperationException($"{nameof(ReadBillingPortalLinkError)} holds no value.");
    }

    private static Task<ReadBillingPortalLinkError> Create(FailedResponse response) =>
        response.StatusCode switch
        {
            422 => response.Json<ErrorListResponseModel>().As(AsErrorListResponseModel),
            429 => response.Json<TooManyManagementLinkRequestsErrorReadBillingPortalLink>().As(
                AsTooManyManagementLinkRequestsErrorReadBillingPortalLink),
            _ => response.RawBody().As(AsFallback)
        };

    internal static ApiErrorResponse<ReadBillingPortalLinkError> Response { get; } = new(Create);
}
