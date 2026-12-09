using System.Collections.Concurrent;
using HarmonyLib;
using Verse;
using Waylith;

namespace RigidGeometryExperiment;

public sealed class CombatRuntimeMod : Mod
{
    private static CombatRuntimeMod? observer;
    private readonly ConcurrentQueue<object> errors = new();
    private readonly CombatRuntimeManifest manifest;
    private bool deferredCallback;
    private bool bootCompleted;
    private readonly Harmony harmony = new("RimExodus.DeltaV.CombatRuntime.Tests.Observer");

    public CombatRuntimeMod(ModContentPack content) : base(content)
    {
        if (!GenCommandLine.TryGetCommandLineArg("CombatRuntimeManifest", out string path))
            throw new InvalidOperationException("Test Mod requires its isolated manifest.");
        manifest = CombatRuntimeManifest.Load(path);
        if (observer != null) throw new InvalidOperationException("Duplicate test Mod instance.");
        observer = this;
        harmony.Patch(AccessTools.Method(typeof(Log), nameof(Log.Error), [typeof(string)]),
            prefix: new HarmonyMethod(typeof(CombatRuntimeMod), nameof(ObserveError)));
        EngineApplication.Instance.Runtime.App.BootCompleted += OnBootCompleted;
        LongEventHandler.ExecuteWhenFinished(() => deferredCallback = true);
        CombatRuntimeManifest.Write(Path.Combine(manifest.RunRoot, "output", "mod-entry.json"),
            new { manifest.RunId, processId = Environment.ProcessId, stage = "native Mod constructor" });
        if (manifest.Fault == "load-error") Log.Error("Intentional native test-Mod load-error probe.");
    }

    // Void observer: native errors are neither suppressed, cleared, nor converted to warnings.
    private static void ObserveError(string text) => observer?.errors.Enqueue(new { text, stack = Environment.StackTrace });

    private void OnBootCompleted()
    {
        if (bootCompleted) throw new InvalidOperationException("Duplicate native BootCompleted.");
        bootCompleted = true;
        if (manifest.Fault is "timeout" or "missing-report") return;
        object? details = null;
        try { details = CombatRuntimeChecks.Run(manifest, deferredCallback); }
        catch (Exception error) { errors.Enqueue(new { text = error.ToString() }); }
        CombatRuntimeManifest.Write(Path.Combine(manifest.RunRoot, "output", "checks.json"), new {
            passed = errors.IsEmpty, manifest.RunId, manifest.Group, gate = "native-environment-definitions",
            processId = Environment.ProcessId, bootCompleted, completeCombat = false, errors = errors.ToArray(), details
        });
        // Original -QuitAfterBoot owns normal shutdown; the outer controller owns final success.
    }
}
