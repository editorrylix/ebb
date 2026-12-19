using System.Text.Json;

namespace Earshot.Core.Music;

/// <summary>
/// Records the volumes music apps should go back to while they are ducked. Windows remembers
/// each app's mixer volume, so if Earshot were killed mid-duck, Spotify could stay quiet for
/// good. The journal lets the next launch put things right.
/// </summary>
public sealed class VolumeJournal
{
    private readonly string _path;

    public VolumeJournal(string directory)
    {
        _path = Path.Combine(directory, "restore-volumes.json");
    }

    public void Write(IReadOnlyDictionary<string, float> baselines)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(baselines));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort only.
        }
    }

    public Dictionary<string, float> Read()
    {
        try
        {
            if (File.Exists(_path))
            {
                var data = JsonSerializer.Deserialize<Dictionary<string, float>>(File.ReadAllText(_path));
                if (data is not null)
                    return new Dictionary<string, float>(data, StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
    }

    public void Delete()
    {
        try { File.Delete(_path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
