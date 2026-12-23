using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fiefdom;

/// <summary>
/// A cross-save Custom Job preset saved locally on the player's machine (<c>%LOCALAPPDATA%\Meitou\fiefdom_presets.json</c>).
/// Stores only town-wide/generic duties (site-specific duties such as a particular bench or gate cannot transfer across towns).
/// In multiplayer, the client reads its local preset and sends its fields through the networked <see cref="ApplyCustomJobPreset"/> command.
/// </summary>
public sealed record CustomJobPreset(
    string Name,
    int Capacity,
    bool GuardClass,
    bool StewardFills,
    IReadOnlyList<CustomDutyKind> Duties);

/// <summary>
/// Reads and writes cross-save Custom Job presets as UTF-8 JSON with atomic temp-file replacement.
/// </summary>
public static class CustomJobPresets
{
    static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    static readonly object s_lock = new();
    static List<CustomJobPreset>? s_cache;
    static string? s_customPath;

    /// <summary>
    /// Default file path for saved presets (<c>%LOCALAPPDATA%\Meitou\fiefdom_presets.json</c>).
    /// </summary>
    internal static string FilePath => s_customPath ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Meitou",
        "fiefdom_presets.json");

    /// <summary>
    /// Overrides the preset file path for isolated unit tests; pass null to restore the default path.
    /// </summary>
    internal static void SetPathForTest(string? path)
    {
        lock (s_lock)
        {
            s_customPath = path;
            s_cache = null;
        }
    }

    /// <summary>
    /// Creates a transferable preset from <paramref name="job"/>, keeping only town-wide duties (returning how many site-specific duties were omitted).
    /// </summary>
    public static CustomJobPreset FromView(CustomJobView job, out int skippedSiteDuties)
    {
        var duties = new List<CustomDutyKind>();
        skippedSiteDuties = 0;
        foreach (var d in job.Duties)
        {
            if (Array.IndexOf(CustomDuty.AllTownWide, d.Kind) < 0)
            {
                skippedSiteDuties++;
                continue;
            }
            if (!duties.Contains(d.Kind)) duties.Add(d.Kind);
        }
        return new CustomJobPreset(job.Name.Trim(), Math.Clamp(job.Capacity, 0, 50), job.GuardClass, job.StewardFills, duties);
    }

    /// <summary>
    /// Loads all saved presets, sorted alphabetically by name. Returns an empty list if none are saved or if the file cannot be read.
    /// </summary>
    public static IReadOnlyList<CustomJobPreset> LoadAll()
    {
        lock (s_lock)
        {
            if (s_cache is not null) return s_cache;
            s_cache = ReadFromDisk(FilePath);
            return s_cache;
        }
    }

    /// <summary>
    /// Saves or overwrites a preset matching <paramref name="preset"/>.<see cref="CustomJobPreset.Name"/> (case-insensitive).
    /// </summary>
    public static bool Save(CustomJobPreset preset)
    {
        string cleanName = (preset.Name ?? "").Trim();
        if (cleanName.Length == 0) return false;
        if (cleanName.Length > 36) cleanName = cleanName[..36].Trim();
        var cleanDuties = (preset.Duties ?? [])
            .Where(k => Array.IndexOf(CustomDuty.AllTownWide, k) >= 0)
            .Distinct()
            .ToList();
        var normalized = preset with
        {
            Name = cleanName,
            Capacity = Math.Clamp(preset.Capacity, 0, 50),
            Duties = cleanDuties,
        };

        lock (s_lock)
        {
            var list = new List<CustomJobPreset>(s_cache ?? ReadFromDisk(FilePath));
            list.RemoveAll(p => string.Equals(p.Name, cleanName, StringComparison.OrdinalIgnoreCase));
            list.Add(normalized);
            list.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
            if (!WriteToDisk(FilePath, list)) return false;
            s_cache = list;
            return true;
        }
    }

    /// <summary>
    /// Removes a saved preset by name (case-insensitive).
    /// </summary>
    public static bool Delete(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        lock (s_lock)
        {
            var list = new List<CustomJobPreset>(s_cache ?? ReadFromDisk(FilePath));
            int removed = list.RemoveAll(p => string.Equals(p.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
            if (removed == 0) return false;
            if (!WriteToDisk(FilePath, list)) return false;
            s_cache = list;
            return true;
        }
    }

    static List<CustomJobPreset> ReadFromDisk(string path)
    {
        try
        {
            if (!File.Exists(path)) return [];
            string json = File.ReadAllText(path, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<List<CustomJobPreset>>(json, JsonOptions);
            if (parsed is null) return [];
            var result = new List<CustomJobPreset>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in parsed)
            {
                if (string.IsNullOrWhiteSpace(p.Name)) continue;
                string cleanName = p.Name.Trim();
                if (!seen.Add(cleanName)) continue;
                var duties = (p.Duties ?? []).Where(k => Array.IndexOf(CustomDuty.AllTownWide, k) >= 0).Distinct().ToList();
                result.Add(new CustomJobPreset(cleanName, Math.Clamp(p.Capacity, 0, 50), p.GuardClass, p.StewardFills, duties));
            }
            result.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
            return result;
        }
        catch
        {
            return [];
        }
    }

    static bool WriteToDisk(string path, List<CustomJobPreset> presets)
    {
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            string json = JsonSerializer.Serialize(presets, JsonOptions);
            File.WriteAllText(tmp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
