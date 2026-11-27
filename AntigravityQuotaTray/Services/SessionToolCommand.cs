using System.Text.Json;

namespace AntigravityQuotaTray.Services;

internal static class SessionToolCommand
{
    internal static string? Read(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString();
            if (text is null || !text.TrimStart().StartsWith('{'))
            {
                return text;
            }

            try
            {
                using var document = JsonDocument.Parse(text);
                return Read(document.RootElement);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        return SessionLogReader.Content(value.Property("command")) ?? value.Text("command_line") ??
            value.Text("CommandLine") ?? value.Text("cmd");
    }
}

