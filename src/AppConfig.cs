using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PocketDesk;

sealed class AppConfig
{
    public int HttpPort { get; set; } = 9440;
    public int HttpsPort { get; set; } = 9441;
    public int Fps { get; set; } = 60;
    public int BitrateMbps { get; set; } = 30;
    public int Monitor { get; set; } = 0;
    public bool DrawCursor { get; set; } = true;
    /// <summary>Give the device a screen of its own shape instead of mirroring the monitor.</summary>
    public bool FitDevice { get; set; } = true;
    public string Ffmpeg { get; set; } = "ffmpeg";

    [JsonIgnore] public string FilePath { get; private set; } = "";

    static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };

    public static AppConfig Load(string path)
    {
        AppConfig cfg;
        try { cfg = File.Exists(path) ? JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path)) ?? new() : new(); }
        catch (Exception ex) { AppLog.Write("settings unreadable, using defaults: " + ex.Message); cfg = new(); }
        cfg.FilePath = path;
        return cfg;
    }

    public void Save()
    {
        try { File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Opts)); }
        catch (Exception ex) { AppLog.Write("settings save failed: " + ex.Message); }
    }
}

/// <summary>Devices the user has allowed once on the PC.</summary>
sealed class Devices
{
    readonly string path;
    readonly object gate = new();
    List<Entry> list = new();

    /// <summary>Key is a hash of the device's public key; the private key never leaves the device.</summary>
    public sealed record Entry(string Key, string Name, string Ip, DateTime Added);

    public Devices(string path)
    {
        this.path = path;
        try { if (File.Exists(path)) list = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(path)) ?? new(); }
        catch { list = new(); }
    }

    /// <summary>Checks that the device holds the private key, so nothing it sends can be reused by someone else.</summary>
    public static bool Proves(string key, string nonce, string signature)
    {
        try
        {
            using var k = ECDsa.Create();
            k.ImportSubjectPublicKeyInfo(Convert.FromBase64String(key), out _);
            return k.KeySize == 256 && k.VerifyData(Encoding.UTF8.GetBytes("PocketDesk login\n" + nonce), Convert.FromBase64String(signature),
                HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException) { return false; }
    }

    static string Hash(string id) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)));

    public static bool IsValidKey(string key) => key.Length is >= 100 and <= 200;

    public bool IsKnown(string key) { lock (gate) return list.Any(e => e.Key == Hash(key)); }

    public void Add(string key, string name, string ip)
    {
        lock (gate)
        {
            list.RemoveAll(e => e.Key == Hash(key));
            list.Add(new Entry(Hash(key), name, ip, DateTime.Now));
            Save();
        }
    }

    public int Count { get { lock (gate) return list.Count; } }

    public void Clear() { lock (gate) { list.Clear(); Save(); } }

    void Save()
    {
        try { File.WriteAllText(path, JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true })); }
        catch (Exception ex) { AppLog.Write("devices save failed: " + ex.Message); }
    }
}
