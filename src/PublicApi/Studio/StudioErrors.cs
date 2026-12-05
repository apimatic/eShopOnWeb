using System;
using System.Linq;
using System.Net;
using System.Text.Json;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The one place provider failures become the app's failures.</summary>
public static class StudioErrors
{
    public static bool IsUnauthorized(Exception ex) => ex is ApiException api && api.StatusCode == HttpStatusCode.Unauthorized;

    public static StudioException Map(Exception ex)
    {
        switch (ex)
        {
            case StudioException s:
                return s;
            case ApiException api:
                return MapApi(api);
            case SdkTimeoutException t:
                return new StudioException(504, "The studio did not answer in time.", t);
            case SdkConnectionException c:
                return new StudioException(503, "The studio could not be reached.", c);
            case AuthSchemeException a:
                return new StudioException(503, "The studio is temporarily unavailable.", a);
            default:
                return new StudioException(500, "Unexpected studio error.", ex);
        }
    }

    private static StudioException MapApi(ApiException api)
    {
        var status = (int)api.StatusCode;
        // Our credentials, our quota, a body we could not read, or the provider failing: not the caller's fault.
        if (api is ResponseDeserializationException || status is 401 or 403 or 429 || status >= 500 || status < 400)
            return new StudioException(status == 429 ? 503 : 502, "The studio is temporarily unavailable.", api);

        var reason = ReadReason(api) ?? "The studio refused the request.";
        return new StudioException(status == 400 ? 422 : status, reason, api);
    }

    /// <summary>Provider error code and message from a body shaped {"Error":{"Message","Code"}}.</summary>
    public static string? ReadReason(ApiException api)
    {
        try
        {
            if (api is ApiException<RawError> raw)
            {
                using var doc = JsonDocument.Parse(raw.Error.ReadAsString());
                if (doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
                {
                    var code = e.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                    var msg = e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                    var text = string.Join(": ", new[] { code, msg }.Where(x => !string.IsNullOrWhiteSpace(x)));
                    return text.Length == 0 ? null : text;
                }
            }
        }
        catch (Exception)
        {
            // body was not JSON: fall through
        }
        return null;
    }
}
