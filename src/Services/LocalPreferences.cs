using System.Text.Json;
using Vantage.Common;

namespace Vantage.Services;

public static class LocalPreferences
{
    private static readonly object Gate = new();
    private static readonly string FolderPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Vantage");
    public const string FileName = "settings.json";
    private static readonly string FilePath = Path.Combine(FolderPath, FileName);
    private static Dictionary<string, JsonElement>? _values;

    public static bool GetBool(string key, bool defaultValue)
    {
        lock (Gate)
        {
            var values = Load();
            return values.TryGetValue(key, out var value)
                && value.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? value.GetBoolean()
                    : defaultValue;
        }
    }

    public static string GetString(string key, string defaultValue)
    {
        lock (Gate)
        {
            var values = Load();
            return values.TryGetValue(key, out var value)
                && value.ValueKind == JsonValueKind.String
                    ? value.GetString() ?? defaultValue
                    : defaultValue;
        }
    }

    public static void SetBool(string key, bool value) => Set(key, JsonSerializer.SerializeToElement(value, JsonDefaults.Persist));

    public static void SetString(string key, string value) => Set(key, JsonSerializer.SerializeToElement(value, JsonDefaults.Persist));

    private static Dictionary<string, JsonElement> Load()
    {
        if (_values is not null) return _values;

        try
        {
            if (File.Exists(FilePath))
            {
                _values = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                    File.ReadAllText(FilePath),
                    JsonDefaults.Persist);
            }
        }
        catch
        {
            _values = null;
        }

        return _values ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
    }

    private static void Set(string key, JsonElement value)
    {
        lock (Gate)
        {
            var values = Load();
            values[key] = value;
            Write(values);
        }
    }

    /// <summary>
    /// Puts the settings file back to what Vantage holds when something other
    /// than Vantage changed it, such as a command during an agent run, and says
    /// whether it had to. Only Vantage writes this file while it runs.
    /// </summary>
    public static bool RestoreIfChanged()
    {
        lock (Gate)
        {
            if (_values is null) return false;
            Dictionary<string, JsonElement>? onDisk = null;
            try
            {
                if (File.Exists(FilePath))
                    onDisk = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(FilePath), JsonDefaults.Persist);
            }
            catch
            {
                onDisk = null;
            }
            // The same settings, however the file is laid out, need nothing.
            var same = onDisk is null
                ? _values.Count == 0
                : onDisk.Count == _values.Count && _values.All(pair =>
                    onDisk.TryGetValue(pair.Key, out var value) && value.GetRawText() == pair.Value.GetRawText());
            if (same) return false;
            Write(_values);
            return true;
        }
    }

    private static void Write(Dictionary<string, JsonElement> values)
    {
        try
        {
            Directory.CreateDirectory(FolderPath);
            var temporaryPath = FilePath + ".tmp";
            var json = JsonSerializer.Serialize(values, JsonDefaults.Persist);
            File.WriteAllText(temporaryPath, json);
            File.Move(temporaryPath, FilePath, true);
            RunSnapshot.Saved(FileName, json);
        }
        catch
        {
            // A preference write must never interrupt the app.
        }
    }
}
