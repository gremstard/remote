// Persisted pairings: <dataDir>/devices.json (the Mac app keeps the same records in UserDefaults).
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CardputerRemote;

public sealed record PairedDevice(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("keyHex")] string KeyHex,
    [property: JsonPropertyName("lastIP")] string LastIP)
{
    [JsonIgnore] public byte[] Key => Hex.Decode(KeyHex) ?? Array.Empty<byte>();
}

[JsonSerializable(typeof(List<PairedDevice>))]
[JsonSourceGenerationOptions(WriteIndented = true)]
internal partial class DeviceJson : JsonSerializerContext { }

/// Not thread-safe: the engine only uses it on its queue. Construct one before the engine to seed
/// pairings (tests).
public sealed class DeviceStore
{
    private readonly string _path;
    private List<PairedDevice> _devices = new();

    public DeviceStore(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        _path = Path.Combine(dataDir, "devices.json");
        try
        {
            if (File.Exists(_path)) _devices = JsonSerializer.Deserialize(File.ReadAllText(_path), DeviceJson.Default.ListPairedDevice) ?? new();
        }
        catch (Exception e) { Console.Error.WriteLine($"devices.json unreadable, starting empty: {e.Message}"); }
    }

    public IReadOnlyList<PairedDevice> Devices => _devices;
    public PairedDevice? Get(string id) => _devices.FirstOrDefault(d => d.Id == id);

    public void Upsert(PairedDevice d)
    {
        _devices.RemoveAll(x => x.Id == d.Id);
        _devices.Add(d);
        Save();
    }

    public void Remove(string id) { _devices.RemoveAll(x => x.Id == id); Save(); }

    /// Atomic write: temp file in the same folder, then rename over the old one.
    private void Save()
    {
        try
        {
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_devices, DeviceJson.Default.ListPairedDevice));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception e) { Console.Error.WriteLine($"Saving devices.json failed: {e.Message}"); }
    }
}
