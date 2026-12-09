using System.Security.Principal;
using Verse;
using Waylith;

namespace RigidGeometryExperiment;

internal static class CombatRuntimeChecks
{
    internal static object Run(CombatRuntimeManifest manifest, bool deferredCallback)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("This isolation gate requires Windows.");
        manifest.VerifyRuntime();
        manifest.VerifyInputs();
        if (WindowsIdentity.GetCurrent().User?.Value != manifest.Sid)
            throw new InvalidOperationException("Native process has the wrong Windows SID.");
        if (!CombatRuntimeManifest.SamePath(Environment.ProcessPath!, Path.Combine(manifest.GameRoot, "RimWorld.exe")))
            throw new InvalidOperationException("Frozen original RimWorld.exe is not the process entry point.");
        var app = EngineApplication.Instance.Runtime.App;
        if (!EngineApplication.Instance.Headless || Environment.CurrentManagedThreadId != app.MainThreadId)
            throw new InvalidOperationException("Boot check is not on the native headless main thread.");
        if (!PlayDataLoader.Loaded || LongEventHandler.AnyEventNowOrWaiting || !deferredCallback)
            throw new InvalidOperationException("Native play-data/deferred initialization has not completed.");
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!CombatRuntimeManifest.SamePath(profile, manifest.Profile))
            throw new InvalidOperationException("Native process profile differs from the isolation probe.");
        foreach (string path in new[] { app.PersistentDataPath, app.LogDataPath, app.TemporaryCachePath })
            if (!CombatRuntimeManifest.IsUnder(path, profile)) throw new InvalidOperationException("Native writable path escaped test profile: " + path);
        if (!CombatRuntimeManifest.IsUnder(app.CacheDataPath, manifest.RunRoot) ||
            !CombatRuntimeManifest.SamePath(GenFilePaths.SaveDataFolderPath, Path.Combine(manifest.RunRoot, "userdata")))
            throw new InvalidOperationException("Native save/cache path escaped the run directory.");
        string[] actual = LoadedModManager.RunningModsListForReading.Select(m => m.PackageId).ToArray();
        if (!actual.SequenceEqual(manifest.ModIds, StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("Native loaded mod order differs: " + string.Join(", ", actual));
        foreach (var mod in LoadedModManager.RunningModsListForReading)
        {
            if (!CombatRuntimeManifest.IsUnder(mod.RootDir, manifest.GameRoot))
                throw new InvalidDataException("Mod loaded outside frozen installation: " + mod.RootDir);
            foreach (var assembly in mod.assemblies.loadedAssemblies) _ = assembly.GetTypes();
        }
        if (DefDatabase<ThingDef>.DefCount == 0 || DefDatabase<TerrainDef>.DefCount == 0)
            throw new InvalidDataException("Empty native definition databases.");
        foreach (ThingDef def in DefDatabase<ThingDef>.AllDefs.Where(d => d.graphicData != null))
            if (def.graphicData.Graphic == null) throw new InvalidDataException("Missing native graphic: " + def.defName);
        return new {
            checks = new[] { "original executable and game CLR", "dedicated SID/profile", "native main thread and BootCompleted",
                "native deferred callbacks drained", "frozen native mod order and assembly types", "definition databases and graphics" },
            definitions = LoadedModManager.RunningModsListForReading.Select(m => new { packageId = m.PackageId, count = m.AllDefs.Count() }).ToArray(),
            paths = new { profile, app.DataPath, app.PersistentDataPath, app.LogDataPath, app.CacheDataPath, app.TemporaryCachePath },
            assemblies = manifest.LoadedAssemblies()
        };
    }
}
