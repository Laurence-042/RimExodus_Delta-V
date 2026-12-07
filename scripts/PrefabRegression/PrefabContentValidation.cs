using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Xml;
using HarmonyLib;
using RimExodus.Maps;
using Verse;

internal readonly struct PrefabEnvironmentRequirements
{
    internal readonly bool RequireEnvironment, RequireRoofCoverage;
    internal readonly float? ExpectedTemperature, ExpectedVacuum;

    internal PrefabEnvironmentRequirements(bool requireEnvironment = false, bool requireRoofCoverage = false,
        float? expectedTemperature = null, float? expectedVacuum = null)
    {
        RequireEnvironment = requireEnvironment;
        RequireRoofCoverage = requireRoofCoverage;
        ExpectedTemperature = expectedTemperature;
        ExpectedVacuum = expectedVacuum;
    }
}

internal static class PrefabContentValidation
{
    internal static MapPrefabDocument Validate(XmlDocument xml, string label, PrefabEnvironmentRequirements requirements,
        List<string> errors, Action<bool, string> check)
    {
        // Use the production environment reader without bootstrapping the game's content Def databases.
        var environmentXml = (XmlDocument)xml.CloneNode(true);
        foreach (string xpath in new[] { "/MapPrefab/prefab/terrain", "/MapPrefab/foundations", "/MapPrefab/roofs" })
        {
            var node = environmentXml.SelectSingleNode(xpath);
            node?.ParentNode.RemoveChild(node);
        }
        environmentXml.SelectSingleNode("/MapPrefab/thingStates")?.RemoveAll();
        MapPrefabDocument document;
        var harmony = new Harmony("DeltaV.OfflinePrefab.Environment");
        bool profiling = DeepProfiler.enabled;
        harmony.Patch(AccessTools.PropertyGetter(typeof(Prefs), nameof(Prefs.LogVerbose)),
            prefix: new HarmonyMethod(typeof(PrefabContentValidation), nameof(QuietLog)));
        try { document = MapPrefabDocument.FromXml(environmentXml.OuterXml); }
        catch (Exception error) { throw new InvalidDataException(label + " REF environment validation failed", error); }
        finally { DeepProfiler.enabled = profiling; harmony.UnpatchAll(harmony.Id); }
        check(true, label + " REF environment validation");

        var samples = document.environment;
        if (requirements.RequireEnvironment)
            check(samples.Count > 0, label + " requires environment samples");
        if (requirements.RequireRoofCoverage)
        {
            var covered = xml.SelectNodes("/MapPrefab/roofs/li/pos|/MapPrefab/foundations/li[def='DeltaV_MoonPool']/pos")
                .Cast<XmlNode>().Select(n => IntVec3.FromString(n.InnerText)).ToHashSet();
            check(samples.SelectMany(e => e.cells).ToHashSet().SetEquals(covered),
                label + " environment covers exactly the roof and moonpool cells");
        }
        if (requirements.ExpectedTemperature is float temperature)
            check(samples.All(e => e.temperature == temperature), label + $" sample temperature equals {temperature}");
        if (requirements.ExpectedVacuum is float vacuum)
            check(samples.All(e => e.vacuum == vacuum), label + $" sample vacuum equals {vacuum}");

        var registry = new LoadedObjectDirectory();
        int before = errors.Count;
        foreach (XmlNode node in xml.SelectNodes("/MapPrefab/thingStates/li/state/saveable/descendant-or-self::*[def and id]"))
        {
            // RimWorld also registers the numeric suffix across different ThingDef prefixes.
            var thing = (ThingWithComps)RuntimeHelpers.GetUninitializedObject(typeof(ThingWithComps));
            thing.def = (ThingDef)RuntimeHelpers.GetUninitializedObject(typeof(ThingDef));
            thing.def.defName = node["def"].InnerText;
            thing.thingIDNumber = Thing.IDNumberFromThingID(node["id"].InnerText);
            registry.RegisterLoaded(thing);
        }
        check(errors.Count == before, label + " native root and nested Thing IDs: " + string.Join("\n", errors.Skip(before)));
        if (Path.GetFileNameWithoutExtension(label) == "OdysseyBoardingPlatform")
            CheckBoardingPlatform(xml, label, check);
        return document;
    }

    private static void CheckBoardingPlatform(XmlDocument xml, string path, Action<bool, string> check)
    {
        // The layout generator resolves footprint and inherited Def data against the installed game.
        // Register the names here so REF reads every real record instead of stripping its payload.
        foreach (string name in xml.SelectNodes("/MapPrefab/thingStates/li/def|/MapPrefab/thingStates/li/stuff")
            .Cast<XmlNode>().Select(n => n.InnerText).Distinct())
        {
            if (DefDatabase<ThingDef>.GetNamedSilentFail(name) != null) continue;
            var def = (ThingDef)RuntimeHelpers.GetUninitializedObject(typeof(ThingDef));
            def.defName = name;
            DefDatabase<ThingDef>.Add(def);
        }
        foreach (string name in new[] {"MetalTile", "Substructure"})
        {
            var def = (TerrainDef)RuntimeHelpers.GetUninitializedObject(typeof(TerrainDef));
            def.defName = name;
            def.isFoundation = name == "Substructure";
            DefDatabase<TerrainDef>.Add(def);
        }
        DefDatabase<RoofDef>.Add(new RoofDef { defName = "RoofConstructed" });
        var full = MapPrefabDocument.Load(path);
        check(full.thingEntries.Count == xml.SelectNodes("/MapPrefab/thingStates/li").Count
            && full.thingEntries.All(e => e.def != null && e.stateXml != null),
            "strict REF reader loads every platform building and its Scribe state");
        HashSet<IntVec3> Cells(string xpath) => xml.SelectNodes("/MapPrefab/" + xpath)
            .Cast<XmlNode>().Select(n => IntVec3.FromString(n.InnerText)).ToHashSet();
        var foundations = Cells("foundations/li/pos");
        var roofs = Cells("roofs/li/pos");
        var open = Cells("noRoof/li");
        check(full.terrain.SelectMany(data => data.rects).SelectMany(rect => rect.Cells).ToHashSet().SetEquals(foundations),
            "native terrain rectangles exactly cover the platform deck");
        var doors = Cells("thingStates/li[def='Door']/pos");
        var relay = Cells("thingStates/li[def='MechRelay' and state/saveable/inert='True']/pos");
        var helm = Cells("thingStates/li[def='PilotConsole']/pos");
        check(relay.Count == 1 && helm.Count == 1 && doors.Count > 0
            && xml.SelectNodes("/MapPrefab/thingStates/li[def='DeltaV_PrefabPawnMarker' or state/saveable/kindDef]").Count == 0,
            "base platform has an inert relay, helm, doors and empty guard positions");
        foreach (var rot in new[] { Rot4.North, Rot4.East, Rot4.South, Rot4.West })
        {
            IntVec3 Place(IntVec3 local) => new IntVec3(50, 0, 50) + RimWorld.PrefabUtility.GetAdjustedLocalPosition(local, rot);
            var deck = foundations.Select(Place).ToHashSet();
            var cabin = roofs.Select(Place).ToHashSet();
            var outside = open.Select(Place).ToHashSet();
            check(!cabin.Overlaps(outside) && deck.SetEquals(cabin.Concat(outside))
                && cabin.Contains(Place(helm.Single())) && outside.Contains(Place(relay.Single()))
                && doors.Select(Place).Any(door => GenAdj.CardinalDirections.Any(d => outside.Contains(door + d))),
                "rotated platform retains roof coverage and a door onto the open deck " + rot.AsInt);
        }
    }

    private static bool QuietLog(ref bool __result) { __result = false; return false; }
}
