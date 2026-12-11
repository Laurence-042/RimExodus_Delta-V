using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using DeltaV;
using HarmonyLib;
using RimExodus.Maps;
using RimWorld;
using Verse;

internal static partial class Program
{
    static Action queuedTutorialTransition;
    static int courseEntryCalls;
    static bool CaptureTutorialTransition(Action action) { queuedTutorialTransition = action; return false; }
    static bool CaptureCourseEntry() { courseEntryCalls++; return false; }
    static bool BerthedSceneLogVerbose(ref bool __result) { __result = false; return false; }

    static void BerthedScenes(Game game, Harmony harmony, string directory)
    {
        harmony.Patch(AccessTools.PropertyGetter(typeof(Prefs), nameof(Prefs.LogVerbose)),
            prefix: new HarmonyMethod(typeof(Program), nameof(BerthedSceneLogVerbose)));
        var portDef = PilotFixtureDef("DeltaV_DockingPort");
        portDef.thingClass = typeof(Building_DockingPort);
        var passageDef = PilotFixtureDef("DeltaV_DockingPassage");
        passageDef.thingClass = typeof(Building_DockingChannel);
        passageDef.useHitPoints = bool.Parse(SourceChain(passageDef.defName)
            .Select(n => n["useHitPoints"]?.InnerText).First(v => v != null));
        DefDatabase<ThingDef>.Add(portDef);
        DefDatabase<ThingDef>.Add(passageDef);
        var channelTerrain = Raw<TerrainDef>(); channelTerrain.defName = "DeltaV_DockingChannel";
        DefDatabase<TerrainDef>.Add(channelTerrain);
        AccessTools.Field(typeof(DefOfHelper), "bindingNow").SetValue(null, true);
        DeltaVDefOf.DeltaV_DockingChannel = channelTerrain;
        AccessTools.Field(typeof(DefOfHelper), "bindingNow").SetValue(null, false);
        foreach (string name in new[] { "ArrivalWithTrainingShip", "ShipyardWithPrototypeShip" })
        {
            var xml = new XmlDocument(); xml.Load(Path.Combine(directory, "Tutorial", name + ".xml"));
            PrefabContentValidation.Validate(xml, name,
                new PrefabEnvironmentRequirements(requireEnvironment: true, requireRoofCoverage: true), errors, Check);
            var nodes = xml.SelectNodes("/MapPrefab/thingStates/li").Cast<XmlNode>().ToList();
            // Supply Def identities only; the complete document and all placement fields
            // must pass the production XML reader before any Scribe/geometry checks.
            foreach (string defName in nodes.SelectMany(n => new[] { n["def"]?.InnerText, n["stuff"]?.InnerText })
                .Where(n => !string.IsNullOrEmpty(n)).Distinct())
            {
                Check(sourceDefs.ContainsKey(defName), name + " source ThingDef exists: " + defName);
                if (DefDatabase<ThingDef>.GetNamedSilentFail(defName) != null) continue;
                var def = Raw<ThingDef>(); def.defName = defName;
                DefDatabase<ThingDef>.Add(def);
            }
            foreach (string defName in xml.SelectNodes("/MapPrefab/prefab/terrain/*").Cast<XmlNode>().Select(n => n.Name)
                .Concat(xml.SelectNodes("/MapPrefab/foundations/li/def").Cast<XmlNode>().Select(n => n.InnerText)).Distinct())
            {
                if (DefDatabase<TerrainDef>.GetNamedSilentFail(defName) != null) continue;
                var def = Raw<TerrainDef>(); def.defName = defName;
                DefDatabase<TerrainDef>.Add(def);
            }
            foreach (string defName in xml.SelectNodes("/MapPrefab/roofs/li/def").Cast<XmlNode>().Select(n => n.InnerText).Distinct())
            {
                if (DefDatabase<RoofDef>.GetNamedSilentFail(defName) != null) continue;
                var def = Raw<RoofDef>(); def.defName = defName;
                DefDatabase<RoofDef>.Add(def);
            }
            var document = MapPrefabDocument.Load(Path.Combine(directory, "Tutorial", name + ".xml"));
            Check(document.thingEntries.Count == nodes.Count, name + " production reader preserves every Thing entry");
            var broken = (XmlDocument)xml.CloneNode(true);
            var passageNode = broken.SelectSingleNode("/MapPrefab/thingStates/li[def='DeltaV_DockingPassage']");
            passageNode.RemoveChild(passageNode["hitPoints"]);
            bool rejected = false;
            try { MapPrefabDocument.FromXml(broken.OuterXml); }
            catch (NullReferenceException) { rejected = true; }
            Check(rejected, name + " production reader rejects the historical missing-hitPoints payload");
            string[] sources = name.StartsWith("Arrival") ? new[] { "ArrivalStation", "TrainingShip" }
                : new[] { "Shipyard", "PrototypeShip" };
            var originalCounts = new Dictionary<string, int>();
            foreach (string source in sources)
            {
                var original = new XmlDocument(); original.Load(Path.Combine(directory, "Tutorial", source + ".xml"));
                foreach (XmlNode def in original.SelectNodes("/MapPrefab/thingStates/li/def"))
                    originalCounts[def.InnerText] = originalCounts.GetValueOrDefault(def.InnerText) + 1;
            }
            Check(nodes.Count == originalCounts.Values.Sum() + 3
                && originalCounts.All(pair => nodes.Count(n => n["def"].InnerText == pair.Key) == pair.Value),
                name + " preserves every source instance and adds only three passage segments");
            var hull = xml.SelectNodes("/MapPrefab/foundations/li/pos").Cast<XmlNode>()
                .Select(n => IntVec3.FromString(n.InnerText)).ToHashSet();
            var consoles = nodes.Where(n => n["def"].InnerText == "PilotConsole")
                .Select(n => IntVec3.FromString(n["pos"].InnerText)).ToList();
            var components = new List<HashSet<IntVec3>>();
            var remaining = new HashSet<IntVec3>(hull);
            while (remaining.Count > 0)
            {
                var component = new HashSet<IntVec3>(); var pending = new Queue<IntVec3>();
                pending.Enqueue(remaining.First());
                while (pending.Count > 0)
                {
                    var c = pending.Dequeue();
                    if (!remaining.Remove(c)) continue;
                    component.Add(c);
                    foreach (var d in GenAdj.CardinalDirections) if (remaining.Contains(c + d)) pending.Enqueue(c + d);
                }
                components.Add(component);
            }
            Check(consoles.Count == (name.StartsWith("Arrival") ? 1 : 2)
                && consoles.All(c => components.Count(domain => domain.Contains(c)) == 1)
                && !components.Any(domain => consoles.Count(domain.Contains) > 1),
                name + " console domains remain independent without channel foundations");
            var ids = nodes.SelectMany(n => n.SelectNodes("state/saveable/descendant-or-self::*[def and id]")
                .Cast<XmlNode>()).Select(n => n["id"].InnerText).ToList();
            Check(ids.Count == ids.Distinct().Count(), name + " full source graph has unique Thing IDs");
            var entries = document.thingEntries.Where(e => e.def == portDef || e.def == passageDef).ToList();
            int passageHealth = int.Parse(SourceChain(passageDef.defName)
                .Select(n => n.SelectSingleNode("statBases/MaxHitPoints")?.InnerText).First(v => v != null));
            Check(entries.Where(e => e.def == passageDef).All(e => e.hitPoints == passageHealth),
                name + " production reader restores passage placement health from Def");
            var size = IntVec2.FromString(xml.DocumentElement["prefab"]["size"].InnerText);
            var allCloneIds = new HashSet<int>();
            for (int turn = 0; turn < 4; turn++)
            {
                var rotation = new Rot4(turn);
                // Real batch Scribe resolves passage -> port references before reidentifying clones.
                var clones = MapPrefabThingState.Instantiate(entries, name, Faction.OfPlayer);
                Check(clones.All(t => allCloneIds.Add(t.thingIDNumber)), name + " repeated imports allocate fresh identities");
                var map = Raw<Map>(); map.info = new MapInfo { Size = new IntVec3(400, 1, 400) };
                game.Maps.Clear(); game.Maps.Add(map);
                map.cellIndices = new CellIndices(map); map.terrainGrid = new TerrainGrid(map);
                var root = new IntVec3(180, 0, 180);
                var passages = clones.OfType<Building_DockingChannel>().ToList();
                Check(passages.Count == 3, name + " restores all three native passage entities");
                Check(passages.All(p => p.HitPoints == passageHealth), name + " Scribe restores full passage health");
                for (int i = 0; i < clones.Count; i++)
                {
                    var cell = root + PrefabUtility.GetAdjustedLocalPosition(entries[i].pos, rotation);
                    if (clones[i] is Building_DockingChannel)
                        map.terrainGrid.topGrid[map.cellIndices.CellToIndex(cell)] = channelTerrain;
                }
                for (int i = 0; i < clones.Count; i++)
                {
                    var thing = clones[i]; var entry = entries[i];
                    if (thing is Building_DockingPort port)
                        port.RebasePrefabLocalState(map, thing.Position - entry.pos, root, rotation);
                    Set(thing, "positionInt", root + PrefabUtility.GetAdjustedLocalPosition(entry.pos, rotation));
                    Set(thing, "rotationInt", rotation.Rotated(Rot4.GetRelativeRotation(Rot4.North, entry.rotation)));
                    Set(thing, "mapIndexOrState", (sbyte)0);
                }
                var connected = clones.OfType<Building_DockingPort>().Single(p => p.ChannelExtended);
                Check(passages.All(p => p.port == connected && p.IsAirtight && p.FreePassage && !p.ExchangeVacuum),
                    name + " native Scribe reference restores a sealed, traversable passage");
                Check(connected.ChannelDependencies.Count() == 4
                    && passages.All(p => connected.ChannelDependencies.Contains(p.Position))
                    && passages.All(p => !hull.Contains(entries[clones.IndexOf(p)].pos)),
                    name + " four-direction rebase preserves channel cleanup ownership and independent hulls");
                Check(clones.All(t => t.Faction == Faction.OfPlayer), name + " native import applies requested faction");
            }
            // Native GenAdj validates every combined footprint, including non-square source buildings.
            var buildings = PrefabBuildings(game, Path.Combine(directory, "Tutorial", name + ".xml"));
            foreach (var (building, node) in buildings)
                Check(building.OccupiedRect().All(c => c.x >= prefabOffset.x && c.z >= prefabOffset.z
                    && c.x < prefabOffset.x + size.x && c.z < prefabOffset.z + size.z), name + " native footprint fits combined canvas");
        }
        var universe = game.GetComponent<UniverseManager>();
        universe.tutorialRun = new TutorialRunState { stage = TutorialStage.PreparingFlight };
        universe.Tutorial.RegisterQuest(new Quest { id = 881, acceptanceTick = 0 });
        var queue = AccessTools.Method(typeof(UniverseManager), "QueueMapTransition");
        var create = AccessTools.Method(typeof(DeltaVTutorialService), "CreateFlightCourse");
        harmony.Patch(queue, prefix: new HarmonyMethod(typeof(Program), nameof(CaptureTutorialTransition)));
        harmony.Patch(create, prefix: new HarmonyMethod(typeof(Program), nameof(CaptureCourseEntry)));
        try
        {
            queuedTutorialTransition = null; courseEntryCalls = 0;
            universe.Tutorial.Resume();
            Check(queuedTutorialTransition != null && courseEntryCalls == 0, "Resume queues course generation at the map boundary");
            queuedTutorialTransition();
            Check(courseEntryCalls == 1, "queued continuation reaches the course entry once");
            Check(AccessTools.Method(typeof(DeltaVTutorialService), "HardDockForCourse") == null
                && AccessTools.Method(typeof(DeltaVTutorialService), "CreateTrainingBerth") == null,
                "initial prefab scenes no longer call runtime berth assembly");
        }
        finally
        {
            harmony.Unpatch(queue, HarmonyPatchType.Prefix, harmony.Id);
            harmony.Unpatch(create, HarmonyPatchType.Prefix, harmony.Id);
            queuedTutorialTransition = null;
        }
    }
}
