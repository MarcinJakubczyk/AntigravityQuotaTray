using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.Services;

public sealed class SettingsStore
{
    private readonly object _gate = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters =
        {
            new SettingsEnumConverter<ProviderDetectionMode>(),
            new SettingsEnumConverter<PrimaryQuotaSource>(),
            new SettingsEnumConverter<TrayIconStyle>(),
            new SettingsEnumConverter<SessionIconStyle>(),
            new SettingsEnumConverter<AppLanguage>()
        }
    };

    public string DirectoryPath { get; }
    public string FilePath { get; }

    public SettingsStore(string? directoryPath = null)
    {
        DirectoryPath = directoryPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AntigravityQuotaTray");
        FilePath = Path.Combine(DirectoryPath, "settings.json");
    }

    public AppSettings Load()
    {
        lock (_gate)
        {
            if (!File.Exists(FilePath))
            {
                return new AppSettings();
            }

            try
            {
                var json = File.ReadAllText(FilePath, Encoding.UTF8);
                var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
                if (settings.PollIntervalMinutes is < 1 or > AppSettings.MaxPollIntervalMinutes)
                {
                    settings.PollIntervalMinutes = AppSettings.DefaultPollIntervalMinutes;
                }

                if (settings.ChartRangeHours is not (6 or 24 or 168))
                {
                    settings.ChartRangeHours = 24;
                }

                if (settings.CodexChartRangeHours is not (6 or 24 or 168))
                {
                    settings.CodexChartRangeHours = 24;
                }

                if (settings.CreditsChartRangeHours is not (6 or 24 or 168))
                    settings.CreditsChartRangeHours = settings.ChartRangeHours;

                return settings;
            }
            catch
            {
                return new AppSettings();
            }
        }
    }

    public void Save(AppSettings settings)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(DirectoryPath);
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            var tmpPath = FilePath + ".tmp";
            File.WriteAllText(tmpPath, json, Encoding.UTF8);
            File.Move(tmpPath, FilePath, overwrite: true);
        }
    }

    private sealed class SettingsEnumConverter<T> : JsonConverter<T> where T : struct, Enum
    {
        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            T value;
            if (reader.TokenType == JsonTokenType.String &&
                Enum.TryParse(reader.GetString(), ignoreCase: true, out value) && Enum.IsDefined(value))
            {
                return value;
            }

            if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var integer))
            {
                value = (T)Enum.ToObject(typeof(T), integer);
                return Enum.IsDefined(value) ? value : default;
            }

            reader.Skip();
            return default;
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString());
    }
}
