using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace RigidGeometryExperiment;

internal sealed class CombatRuntimeManifest
{
    internal static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    public string RunId { get; set; } = "";
    public string GameRoot { get; set; } = "";
    public string RunRoot { get; set; } = "";
    public string RuntimeVersion { get; set; } = "";
    public string Sid { get; set; } = "";
    public string Profile { get; set; } = "";
    public string Group { get; set; } = "";
    public string Fault { get; set; } = "none";
    public string[] ModIds { get; set; } = [];
    public Dictionary<string, string> Inputs { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    internal static CombatRuntimeManifest Load(string path)
    {
        var manifest = JsonSerializer.Deserialize<CombatRuntimeManifest>(File.ReadAllText(path), Json)
            ?? throw new InvalidDataException("Missing manifest.");
        if (!SamePath(path, Path.Combine(manifest.RunRoot, "manifest.json")) || !IsUnder(manifest.GameRoot, manifest.RunRoot) || manifest.RunId.Length == 0)
            throw new InvalidDataException("Manifest path/run identity mismatch.");
        return manifest;
    }
    internal static bool SamePath(string a, string b) => string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
    internal static bool IsUnder(string path, string parent) => Path.GetFullPath(path).StartsWith(Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    internal void VerifyInputs()
    {
        foreach (var pair in Inputs)
            if (!File.Exists(pair.Key) || !string.Equals(Hash(pair.Key), pair.Value, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Frozen input missing or changed: " + pair.Key);
    }
    internal void VerifyRuntime()
    {
        if (RuntimeInformation.FrameworkDescription != ".NET " + RuntimeVersion)
            throw new InvalidOperationException($"Expected game CLR {RuntimeVersion}; actual {RuntimeInformation.FrameworkDescription}.");
        if (!SamePath(typeof(object).Assembly.Location, Path.Combine(GameRoot, "System.Private.CoreLib.dll")))
            throw new InvalidOperationException("Loaded CLR is not the frozen game's CLR.");
        if (AppContext.GetData("WaylithClr.AssemblyNameRedirects") is not string redirects || !redirects.Contains("UnityEngine*=UnityStubs"))
            throw new InvalidOperationException("Native game assembly redirection is absent.");
    }
    internal object[] LoadedAssemblies() => AppDomain.CurrentDomain.GetAssemblies().Where(a => !a.IsDynamic && a.Location.Length > 0)
        .OrderBy(a => a.FullName).Select(a => (object)new { name = a.FullName, path = a.Location, sha256 = Hash(a.Location) }).ToArray();
    internal static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
    internal static void Write(string path, object value) => File.WriteAllText(path, JsonSerializer.Serialize(value, Json));
}
