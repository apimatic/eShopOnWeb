using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using SpinwheelApi.Core.ErrorResponse;
using SpinwheelApi.Core.Exceptions;
using SpinwheelApi.Core.Models;
using SpinwheelApi.Errors;
using SpinwheelApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// Turns Spinwheel failures into <see cref="DebtManagerException"/>s: always a 4xx and a reason the
/// shopper can read. A rejection of the shopper's own input keeps Spinwheel's status (400/404/409);
/// a failure of ours (credentials, quota) or of Spinwheel (5xx, no answer) becomes 424 Failed Dependency
/// or 429, never a 500 and never an SDK message on the wire.
/// </summary>
internal static class SpinwheelErrors
{
    public const int FailedDependency = 424;

    // ---- reasons from the typed error bodies (one Match per operation, every arm named) ----

    public static string Describe(GetUserError e) => e.Match(
        onBadRequestResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        onInternalServerErrorResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        onNotFoundResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        onUnauthorizedResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        otherwise: Reason);

    public static string Describe(UpdateCreditCardError e) => e.Match(
        onBadRequestResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        onInternalServerErrorResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        onNotFoundResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        onUnauthorizedResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        otherwise: Reason);

    public static string Describe(UpdateStudentLoanError e) => e.Match(
        onBadRequestResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        onInternalServerErrorResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        onNotFoundResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        onUnauthorizedResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        otherwise: Reason);

    public static string Describe(UpdateAutoLoanError e) => e.Match(
        onBadRequestResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        onInternalServerErrorResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        onNotFoundResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        onUnauthorizedResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        otherwise: Reason);

    public static string Describe(UpdateHomeLoanError e) => e.Match(
        onBadRequestResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        onInternalServerErrorResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        onNotFoundResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        onUnauthorizedResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        otherwise: Reason);

    public static string Describe(UpdatePersonalLoanError e) => e.Match(
        onBadRequestResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        onInternalServerErrorResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        onNotFoundResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        onUnauthorizedResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        otherwise: Reason);

    public static string Describe(UpdateMiscellaneousLiabilityError e) => e.Match(
        onBadRequestResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        onInternalServerErrorResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        onNotFoundResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        onUnauthorizedResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        otherwise: Reason);

    public static string Describe(RequestLiabilityRefreshError e) => e.Match(
        onInternalServerErrorResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        onLiabilitiesErrorResponse: b => Reason(b.Status),
        onNotFoundResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        onUnauthorizedResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        otherwise: Reason);

    public static string Describe(GetRefreshStatusError e) => e.Match(
        onBadRequestResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        onInternalServerErrorResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        onNotFoundResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        onUnauthorizedResponse: b => Reason(b.Status.Desc, b.Status.AdditionalProperties),
        otherwise: Reason);

    // ---- status → caller-facing 4xx ----

    /// <summary>A Spinwheel error response for <paramref name="action"/> (e.g. "save the account details").</summary>
    public static DebtManagerException FromStatus(HttpStatusCode status, string spinwheelReason, string action, Exception inner)
    {
        var code = (int)status;
        return code switch
        {
            400 or 404 or 409 or 422 => new DebtManagerException(code, $"Spinwheel could not {action}: {spinwheelReason}", inner),
            401 or 403 => new DebtManagerException(FailedDependency,
                $"Spinwheel refused this app's access, so it could not {action}: {spinwheelReason}", inner),
            429 => new DebtManagerException(429, $"Spinwheel is limiting requests right now, so it could not {action}. Try again later.", inner),
            _ => new DebtManagerException(FailedDependency, $"Spinwheel is unavailable, so it could not {action}. Try again.", inner),
        };
    }

    /// <summary>The failures no typed catch handles: unreadable bodies, no answer, missing credentials.</summary>
    public static DebtManagerException FromSdk(SdkException ex, string action) => ex switch
    {
        ResponseDeserializationException rde when (int)rde.StatusCode >= 400 =>
            FromStatus(rde.StatusCode, "the reason could not be read", action, rde),
        ResponseDeserializationException rde =>
            new DebtManagerException(FailedDependency, $"Spinwheel sent an answer the app could not read, so it could not {action}. Try again.", rde),
        ApiException api => FromStatus(api.StatusCode, "the request was refused", action, api),
        SdkTimeoutException => new DebtManagerException(FailedDependency, $"Spinwheel did not answer in time, so the app could not {action}. Try again.", ex),
        SdkConnectionException => new DebtManagerException(FailedDependency, $"Spinwheel could not be reached, so the app could not {action}. Try again.", ex),
        AuthSchemeException => new DebtManagerException(FailedDependency, $"The app's Spinwheel credentials are not configured, so it could not {action}.", ex),
        _ => new DebtManagerException(FailedDependency, $"Spinwheel failed, so the app could not {action}. Try again.", ex),
    };

    // ---- reason text ----

    /// <summary>Spinwheel's human message (<c>status.messages[].desc</c>) when present, else its machine reason.</summary>
    public static string Reason(string? desc, AdditionalProperties? extra)
    {
        var messages = new List<string>();
        if (extra is not null && extra.TryGetElement("messages", out var element))
        {
            messages.AddRange(ReadMessages(element));
        }
        return Join(messages, desc);
    }

    public static string Reason(ResponseStatus? status) =>
        Join(status?.Messages?.Where(m => m is not null).Select(m => m.Desc) ?? Enumerable.Empty<string>(), status?.Desc);

    public static string Reason(RawError raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsBytes());
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Object)
                {
                    var desc = status.TryGetProperty("desc", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                    var messages = status.TryGetProperty("messages", out var m) ? ReadMessages(m) : Enumerable.Empty<string>();
                    return Join(messages, desc);
                }
                if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                {
                    return error.GetString() ?? DefaultReason(raw.StatusCode);
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON (a gateway page, plain text): fall back to the status.
        }
        return DefaultReason(raw.StatusCode);
    }

    private static IEnumerable<string> ReadMessages(JsonElement messages)
    {
        if (messages.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }
        foreach (var message in messages.EnumerateArray())
        {
            if (message.ValueKind == JsonValueKind.Object
                && message.TryGetProperty("desc", out var desc)
                && desc.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(desc.GetString()))
            {
                yield return desc.GetString()!;
            }
        }
    }

    private static string Join(IEnumerable<string> messages, string? desc)
    {
        var text = string.Join("; ", messages.Where(m => !string.IsNullOrWhiteSpace(m)).Distinct());
        if (!string.IsNullOrWhiteSpace(text))
        {
            return text;
        }
        return string.IsNullOrWhiteSpace(desc) ? "no reason given" : desc!;
    }

    private static string DefaultReason(HttpStatusCode status) => $"HTTP {(int)status}";
}
