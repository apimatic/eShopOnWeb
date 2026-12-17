using System;
using System.Collections.Generic;
using System.Text.Json;

namespace BlazorShared.Models;

public class ErrorDetails
{
    public int StatusCode { get; set; }
    public string Message { get; set; } = string.Empty;
    public IReadOnlyList<string> Errors { get; set; } = Array.Empty<string>();
    public override string ToString()
    {
        return JsonSerializer.Serialize(this);
    }
}
