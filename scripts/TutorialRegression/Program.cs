using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Xml;
using DeltaV;
using HarmonyLib;
using RimExodus.Maps;
using RimWorld;
using RimWorld.Planet;
using Verse;
using UnityEngine;

internal static partial class Program
{
    static int checks;
    static readonly List<string> errors = new List<string>();
    static T Raw<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    static void Check(bool condition, string label)
    { if (!condition) throw new Exception(label); checks++; }
    static bool Error(string text) { errors.Add(text); return false; }
    static bool FixtureBuildingMaxHealth(ref int __result)
    {
        __result = 100;
        return false;
    }
    static void Set(object value, string name, object fieldValue) => AccessTools.Field(value.GetType(), name).SetValue(value, fieldValue);

    static int Main(string[] args)
    {
        AssemblyLoadContext.Default.Resolving += (_, name) =>
        {
            string path = Path.Combine(args[0], name.Name + ".dll");
            if (File.Exists(path)) return AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
            path = Path.Combine(AppContext.BaseDirectory, name.Name + ".dll");
            return File.Exists(path) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(path) : null;
        };
        try
        {
            args = RegressionCaseRunner.DriverArguments(args);
            bool shipMotion = args.Length == 5 && args[1] == "ship-motion";
            string prefabRoot = shipMotion ? Path.Combine(Environment.CurrentDirectory,"Common","Prefabs") : args[3];
            string gameData = Directory.Exists(Path.Combine(args[0], "Data"))
                ? Path.Combine(args[0],"Data") : Path.GetFullPath(Path.Combine(args[0], "../../Data"));
            string tutorialPrefabs = Path.Combine(prefabRoot, "Tutorial");
            string records = Path.GetDirectoryName(args[1]);
            var harmony = new Harmony("DeltaV.TutorialRegression");
            Game game = null;
            void Prepare(bool sourceDefs, bool universe = false)
            {
                foreach (string method in new[] { "Error", "Warning" })
                    harmony.Patch(AccessTools.Method(typeof(Log), method, new[] { typeof(string) }),
                        prefix: new HarmonyMethod(typeof(Program), nameof(Error)));
                harmony.Patch(AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.MaxHitPoints)),
                    prefix: new HarmonyMethod(typeof(Program), nameof(FixtureBuildingMaxHealth)));
                DeepProfiler.enabled = false;
                game = Raw<Game>();
                Set(game, "maps", new List<Map>());
                game.currentMapIndex = -1;
                game.components = new List<GameComponent>();
                game.uniqueIDsManager = new UniqueIDsManager();
                game.tickManager = new TickManager();
                game.signalManager = new SignalManager();
                var world = Raw<World>();
                world.factionManager = new FactionManager();
                Set(game, "worldInt", world);
                Current.Game = game;
                if (universe)
                {
                    game.components.Add(new UniverseManager(game));
                    Set(world.factionManager, "ofPlayer", new Faction { def = new FactionDef { isPlayer = true } });
                }
                // Supply the native type resolver with the Mod assembly, without invoking Mod/Unity startup.
                var pack = Raw<ModContentPack>();
                pack.assemblies = new ModAssemblyHandler(pack);
                pack.assemblies.loadedAssemblies.Add(typeof(TutorialRunState).Assembly);
                LoadedModManager.RunningModsListForReading.Add(pack);
                if (sourceDefs)
                {
                    ReadSourceDefs(gameData, Path.GetFullPath(Path.Combine(prefabRoot, "../../1.6/Defs")));
                    InitializeThrusterDefs(prefabRoot);
                }
            }
            if (shipMotion)
            {
                using var logLock = Log.LockMessages();
                Prepare(true);
                Console.WriteLine(SearchMotion(args[2], double.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture),
                    double.Parse(args[4], System.Globalization.CultureInfo.InvariantCulture)));
                return 0;
            }

            var cases = new Dictionary<string, Action>();
            void Add(string name, Action run, bool sourceDefs = false, bool universe = false)
            {
                cases.Add(name, () => {
                    using var logLock = Log.LockMessages();
                    Prepare(sourceDefs, universe);
                    run();
                    Check(errors.Count == 0, "Unexpected native logs: " + string.Join("\n", errors));
                    Console.WriteLine($"PASS {checks} tutorial checks");
                });
            }
            void Content(string path, bool authored = false, bool tutorial = false) =>
                Add("content-" + Path.GetFileNameWithoutExtension(path),
                    () => CheckPrefabContent(new[] { path }, authored, tutorial), true);
            void Flight(string name) => Add("flight-" + name, () => FlightPerformance(records, name), true);
            void Power(string directory, string name) => Add("power-" + name,
                () => PrefabPower(game, Path.Combine(directory, name + ".xml")), true);
            void Rail(string directory, string name, int segments) => Add("rail-" + name,
                () => RailConnections(PrefabBuildings(game, Path.Combine(directory, name + ".xml")),
                    segments, name == "ModuleRailgun"), true);
            void Missiles(string directory) => Add("missile-connections", () =>
                MissileConnections(PrefabBuildings(game, Path.Combine(directory, "ModuleMissile.xml")).Keys), true);
            void LifeSupport(string name) => Add("life-support-" + name,
                () => PrefabLifeSupport(records, game, name), true);

            Add("hydroponics", () => MatureHydroponics(prefabRoot), true);
            Add("thrusters", () => ThrusterThrustChecks(game, harmony, prefabRoot), true);
            Add("shield-settings", () => ShieldSettingChecks(prefabRoot), true);
            string mode = args.Length > 4 ? args[4] : "course";
            switch (mode)
            {
                case "shipyard":
                    Content(Path.Combine(tutorialPrefabs, "Shipyard.xml"), true, true);
                    Power(tutorialPrefabs, "Shipyard");
                    LifeSupport("Shipyard");
                    Add("turrets", () => PrefabTurretGraphs(tutorialPrefabs, new[] { "Shipyard" }), true);
                    Add("shipyard-states", () => ShipyardStates(tutorialPrefabs, harmony), true);
                    Add("shipyard-trade", () => ShipyardTradeState(tutorialPrefabs, harmony), true);
                    break;
                case "ship-search":
                    try
                    {
                        using var batch = JsonDocument.Parse(File.ReadAllText(Path.Combine(args[5], "batch.json")));
                        int selected = batch.RootElement.GetProperty("selected").GetArrayLength();
                        if (selected == 0) throw new InvalidDataException("Ship search supplied no accepted previews.");
                        foreach (int index in Enumerable.Range(0, selected))
                            Add($"ship-search-{index + 1}", () => CheckSearchSelection(args[5], index, game), true);
                    }
                    catch (Exception ex) { cases.Add("ship-search-input", () => throw new InvalidDataException("Invalid ship search batch", ex)); }
                    break;
                case "missile-module":
                    Content(Path.Combine(prefabRoot, "Templates", "Modules", "ModuleMissile.xml"));
                    Missiles(Path.Combine(prefabRoot, "Templates", "Modules"));
                    Power(Path.Combine(prefabRoot, "Templates", "Modules"), "ModuleMissile");
                    break;
                case "modules":
                    string modules = Path.Combine(prefabRoot, "Templates", "Modules");
                    string assemblies = Path.Combine(prefabRoot, "Templates", "Assemblies");
                    foreach (string file in Directory.GetFiles(modules, "*.xml").Concat(Directory.GetFiles(assemblies, "*.xml")).OrderBy(x => x))
                    {
                        Content(file);
                        Power(Path.GetDirectoryName(file), Path.GetFileNameWithoutExtension(file));
                    }
                    Rail(modules, "ModuleRailgun", 5);
                    Rail(assemblies, "AssemblyCombat", 5);
                    Missiles(modules);
                    Flight("AssemblyCombat");
                    Flight("AssemblyIndustrial");
                    Add("turrets", () => PrefabTurretGraphs(modules, new[] { "ModuleHeavyBattery", "ModuleRapidBattery",
                        "ModuleLaserBattery", "ModulePointDefense" }), true);
                    break;
                case "range":
                    foreach (string name in new[] { "WeaponRange", "ShieldTarget" })
                    {
                        Content(Path.Combine(tutorialPrefabs, name + ".xml"), true, true);
                        Power(tutorialPrefabs, name);
                    }
                    Rail(tutorialPrefabs, "WeaponRange", 9);
                    Add("turrets", () => PrefabTurretGraphs(tutorialPrefabs, new[] { "WeaponRange" }), true);
                    Add("state", () => State(game));
                    Add("theory", () => Theory(game, harmony), universe: true);
                    Add("range", () => RangeChecks(game, harmony, prefabRoot), true, universe: true);
                    break;
                case "sector":
                case "sector-destroyer":
                    string sector = Path.Combine(prefabRoot, "Sector");
                    if (mode == "sector-destroyer")
                    {
                        Content(Path.Combine(sector, "Craft", "SectorDestroyer.xml"), true);
                        Flight("SectorDestroyer");
                        Power(Path.Combine(sector, "Craft"), "SectorDestroyer");
                        Rail(Path.Combine(sector, "Craft"), "SectorDestroyer", 7);
                        LifeSupport("SectorDestroyer");
                        break;
                    }
                    foreach (string file in Directory.GetFiles(sector, "*.xml", SearchOption.AllDirectories).OrderBy(x => x))
                        Content(file, true);
                    foreach (string category in new[] { "Craft", "Stations" })
                    foreach (string file in Directory.GetFiles(Path.Combine(sector, category), "*.xml").OrderBy(x => x))
                        Power(Path.GetDirectoryName(file), Path.GetFileNameWithoutExtension(file));
                    foreach (string ship in new[] { "SectorFighter", "SectorGunboat", "SectorFrigate", "SectorDestroyer", "SectorCruiser" })
                        Flight(ship);
                    Rail(Path.Combine(sector, "Craft"), "SectorDestroyer", 7);
                    Add("cruiser-shields", () => CruiserShields(records,
                        Path.Combine(sector, "Craft", "SectorCruiser.xml")), true);
                    foreach (string name in new[] { "SectorFighter", "SectorGunboat", "SectorFrigate", "SectorDestroyer",
                        "SectorCruiser", "SectorTradeStation", "SectorShipyard", "SectorFactoryStation" }) LifeSupport(name);
                    Add("sector-defaults", () => SectorContentDefaults(prefabRoot), true);
                    Add("berths", () => Berths(prefabRoot, sector: true), true);
                    break;
                case "course":
                    foreach (string name in new[] { "ArrivalStation", "TrainingShip", "Salvage", "Shipyard", "PrototypeShip", "WeaponRange", "ShieldTarget" })
                        Content(Path.Combine(tutorialPrefabs, name + ".xml"), true, true);
                    Flight("TrainingShip");
                    Flight("PrototypeShip");
                    foreach (string name in new[] { "TrainingShip", "PrototypeShip", "Shipyard" }) Power(tutorialPrefabs, name);
                    LifeSupport("ArrivalStation");
                    LifeSupport("Shipyard");
                    Add("scenario", () => ScenarioTranslation(prefabRoot));
                    Add("turrets", () => PrefabTurretGraphs(tutorialPrefabs), true);
                    Add("arrival-wreck", () => ArrivalWreck(args[1], args[2], game), true);
                    Add("clothing", () => ArrivalClothing(game, gameData), true);
                    Add("state", () => State(game));
                    Add("theory", () => Theory(game, harmony), universe: true);
                    Add("flight-evidence", () => FlightEvidence());
                    Add("pilot-console", () => PilotConsoleChecks(game, harmony), true, universe: true);
                    Add("environment", () => EnvironmentLayerChecks());
                    Add("focus", () => FocusThread(game, harmony), universe: true);
                    Add("caskets", () => Caskets(args[2]));
                    Add("salvage-deck", () => SalvageDeck(Path.Combine(tutorialPrefabs, "Salvage.xml")), true);
                    Add("public-facilities", () => PublicFacilities(game, harmony), true, universe: true);
                    Add("comms", () => Comms(game, harmony), true, universe: true);
                    Add("berths", () => Berths(prefabRoot), true);
                    Add("course-clearance", () => CourseClearance(game));
                    Add("paths", () => Paths());
                    Add("catalog", () => CatalogPaths());
                    Add("shipyard-states", () => ShipyardStates(tutorialPrefabs, harmony), true);
                    Add("mission", () => MissionChecks(game, harmony, prefabRoot), true, universe: true);
                    Add("shipyard-trade", () => ShipyardTradeState(tutorialPrefabs, harmony), true);
                    break;
                default: throw new ArgumentException("Unknown tutorial mode: " + mode);
            }
            RegressionCaseRunner.Run("Tutorial", cases);
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); Console.Error.WriteLine(string.Join("\n", errors)); return 1; }
        finally { Scribe.ForceStop(); }
    }

    static void CheckSearchSelection(string directory, int index, Game game)
    {
        using var batch = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "batch.json")));
        AccessTools.Field(typeof(DefOfHelper), "bindingNow").SetValue(null, true);
        try
        {
            TerrainDefOf.Space = Raw<TerrainDef>();
            DeltaVDefOf.DeltaV_DockingChannel = Raw<TerrainDef>();
        }
        finally { AccessTools.Field(typeof(DefOfHelper), "bindingNow").SetValue(null, false); }
        var selected = batch.RootElement.GetProperty("selected")[index];
        string name = selected.GetProperty("name").GetString();
        CheckPrefabContent(new[] { Path.Combine(directory, name + ".xml") });
        SearchExport(directory,name);
        FlightPerformance(directory, name);
        string prefabPath = Path.Combine(directory, name + ".xml");
        PrefabPower(game, prefabPath);
        if (name.StartsWith("AssemblyGenerated", StringComparison.Ordinal)) GeneratedDockingChannel(game, prefabPath);
        if (batch.RootElement.TryGetProperty("playerShell", out var shell))
            VerifyPlayerShell(directory, name, shell, batch.RootElement.GetProperty("corridorWidths"));
        if (selected.TryGetProperty("task", out var task))
            VerifyTaskDeck(directory, name, batch.RootElement.GetProperty("deckLimits"), task);
        VerifySearchMotion(Path.Combine(directory, name + ".records.json"));
    }

    static readonly IntVec3 prefabOffset = new IntVec3(20, 0, 20);

    static Dictionary<Building, XmlNode> PrefabBuildings(Game game, string path)
    {
        var xml = new XmlDocument();
        xml.Load(path);
        var size = IntVec2.FromString(xml.DocumentElement["prefab"]["size"].InnerText);
        var map = Raw<Map>();
        map.info = new MapInfo { Size = new IntVec3(size.x + 42, 1, size.z + 42) };
        map.cellIndices = new CellIndices(map);
        map.thingGrid = new ThingGrid(map);
        map.edificeGrid = new EdificeGrid(map);
        Set(game, "maps", new List<Map> { map });

        var defs = new Dictionary<string, ThingDef>();
        var buildings = new Dictionary<Building, XmlNode>();
        foreach (XmlNode entry in xml.SelectNodes("/MapPrefab/thingStates/li"))
        {
            string name = entry["def"].InnerText;
            if (!defs.TryGetValue(name, out var def))
            {
                string Field(string key, string fallback) => SourceChain(name)
                    .Select(n => n.SelectSingleNode(key)?.InnerText).FirstOrDefault(v => v != null) ?? fallback;
                def = Raw<ThingDef>();
                def.defName = name;
                def.category = Enum.Parse<ThingCategory>(Field("category", "Undefined"));
                defs.Add(name, def);
                if (def.category != ThingCategory.Building) continue;
                def.size = IntVec2.FromString(Field("size", "(1,1)"));
                def.passability = Enum.Parse<Traversability>(Field("passability", "Standable"));
                def.rotatable = bool.Parse(Field("rotatable", "true"));
                def.building = new BuildingProperties {
                    isEdifice = bool.Parse(Field("building/isEdifice", "true")),
                    isAttachment = bool.Parse(Field("building/isAttachment", "false")),
                    supportsWallAttachments = bool.Parse(Field("building/supportsWallAttachments", "false")),
                    allowWireConnection = bool.Parse(Field("building/allowWireConnection", "true")) };
                def.comps = new List<CompProperties>();
                if (SourcePower(name).transmits) def.comps.Add(new CompProperties_Power { transmitsPower = true });
            }
            if (def.category != ThingCategory.Building) continue;
            var building = Raw<Building>();
            building.def = def;
            Set(building, "mapIndexOrState", (sbyte)0);
            Set(building, "positionInt", IntVec3.FromString(entry["pos"].InnerText) + prefabOffset);
            Set(building, "rotationInt", new Rot4(int.Parse(entry["rotation"]?.InnerText ?? "0")));
            if (def.comps.Count != 0)
                Set(building, "comps", new List<ThingComp> { new CompPowerTrader { parent = building, props = def.comps[0] } });
            map.thingGrid.Register(building);
            if (def.building.isEdifice) map.edificeGrid.Register(building);
            buildings.Add(building, entry);
        }
        return buildings;
    }

    static PowerNet ConnectedPowerNet(List<Building> transmitters)
    {
        var net = PowerNetMaker.NewPowerNetStartingFrom(transmitters.First());
        Check(net.transmitters.Count == transmitters.Count, "all working transmitters belong to one power net");
        return net;
    }

    static void PrefabPower(Game game, string path)
    {
        var states = PrefabBuildings(game, path);
        var transmitters = states.Keys.Where(b => b.TransmitsPowerNow).ToList();
        string name = Path.GetFileNameWithoutExtension(path);
        if (name == "ShieldTarget")
        {
            RangePowerNet(states, transmitters);
            return;
        }
        if (transmitters.Count == 0 && name != "WeaponRange" && name != "Shipyard") return;
        var net = ConnectedPowerNet(transmitters);
        if (name == "WeaponRange")
        {
            var guard = states.Keys.Single(b => b.def.defName == "DeltaV_ShieldGenerator");
            var terminals = states.Keys.Where(b => b.def.defName.StartsWith("DeltaV_RangeTerminal_")).ToList();
            Check(terminals.Count == 12 && terminals.Append(guard).All(b =>
                PowerConnectionMaker.BestTransmitterForConnector(b.Position, b.Map)?.transNet == net),
                "platform guard, briefing and eleven shield terminals connect to the working power grid");
        }
        if (name == "Shipyard")
        {
            foreach (var group in states.Keys.Where(b => !b.TransmitsPowerNow).GroupBy(b => b.def))
            {
                if (SourcePower(group.Key.defName).watts == 0) continue;
                foreach (var b in group)
                {
                    var mount = b.def.building.isAttachment ? GenConstruct.GetWallAttachedTo(b) : b;
                    Check(mount != null && PowerConnectionMaker.BestTransmitterForConnector(mount.Position, b.Map)?.transNet == net,
                        b.def.defName + " connects to the shipyard power grid at " + b.Position);
                }
            }
        }
    }

    static void GeneratedDockingChannel(Game game, string path)
    {
        var buildings = PrefabBuildings(game, path);
        var port = buildings.Keys.Single(b => b.def.defName == "DeltaV_DockingPort");
        var map = port.Map;
        map.terrainGrid = new TerrainGrid(map);
        Array.Fill(map.terrainGrid.topGrid, TerrainDefOf.Space);
        var deck = Raw<TerrainDef>();
        foreach (XmlNode cell in buildings[port].OwnerDocument.SelectNodes("/MapPrefab/foundations/li/pos"))
            map.terrainGrid.topGrid[map.cellIndices.CellToIndex(IntVec3.FromString(cell.InnerText) + prefabOffset)] = deck;
        var target = port.Position + port.Rotation.FacingCell * 4;
        map.terrainGrid.topGrid[map.cellIndices.CellToIndex(target)] = deck;
        var channel = new List<IntVec3>();
        Check(Building_DockingPort.TryFindChannel(map, port.Position, port.Rotation, 8, channel, out var face)
            && face == target && channel.Count == 3, "native probe reaches the target across three vacuum cells");
    }

    static void CruiserShields(string recordsDirectory, string path)
    {
        var xml = new XmlDocument();
        xml.Load(path);
        var shields = xml.SelectNodes("/MapPrefab/thingStates/li[def='DeltaV_ShieldGenerator']/state/saveable");
        var props = new CompProperties_SpaceShield();
        using var layout = JsonDocument.Parse(File.ReadAllText(Path.Combine(recordsDirectory, "SectorCruiser.layout.json")));
        Check(shields.Count == 2 && layout.RootElement.GetProperty("generationW").GetSingle()
            - layout.RootElement.GetProperty("nameplateLoadW").GetSingle() >= shields.Count * props.recoveryPowerWatts,
            "cruiser has headroom to recharge both guard shields together");
        foreach (XmlNode state in shields)
            Check(state["DeltaV_shieldMode"].InnerText == "Guard"
                && XmlFloat(state, "DeltaV_regularCapacity", -1) == props.regularCapacity
                && XmlFloat(state, "fuel", -1) == props.emergencyCapacity && XmlFloat(state, "currentHitPoints") == -1
                && XmlFloat(state, "DeltaV_shieldGroundRadius", float.PositiveInfinity) <= props.maxGroundRadius,
                "cruiser emitter starts in guard mode with both capacities full");
    }

    static void MissileConnections(IEnumerable<Building> buildings)
    {
        var launchers = buildings.Where(b => b.def.defName == "DeltaV_Weapon_MissileLauncher").ToList();
        var magazines = buildings.Where(b => b.def.defName == "DeltaV_Building_MissileMagazine").ToList();
        Check(launchers.Count == 3 && magazines.Count == 2, "three launchers share two magazines");
        var sockets = sourceDefs[launchers[0].def.defName].SelectNodes(
            "comps/li[@Class='DeltaV.CompProperties_SpaceWeapon']/attachmentSlots/li[external='true']")
            .Cast<XmlNode>().Select(node => new SpaceWeaponAttachmentSlot
            {
                cell = IntVec3.FromString(node["cell"].InnerText),
                external = true,
            }).ToList();
        Check(sockets.Count == 2, "missile launcher declares exactly two exterior weapon slots");
        for (int n = 0; n < 4; n++)
        {
            var turn = new Rot4(n);
            IntVec3 Root(Building b) => PrefabUtility.GetAdjustedThingLocalPosition(b.def, turn, b.Position);
            Rot4 Facing(Building b) => new Rot4((b.Rotation.AsInt + n) % 4);
            bool Fits(Building launcher, Building magazine) => sockets.Any(slot => SpaceWeaponAttachmentSlots.Fits(
                launcher.def, Root(launcher), Facing(launcher), slot, magazine.def, Root(magazine), Facing(magazine)));
            Check(sockets.All(slot => !SpaceWeaponAttachmentSlots.Fits(launchers[0].def,
                Root(launchers[0]), Facing(launchers[0]), slot, magazines[0].def,
                Root(launchers[0]) + slot.cell.RotatedBy(Facing(launchers[0])), new Rot4((Facing(launchers[0]).AsInt + 1) % 4))),
                "exterior slots reject a sideways magazine in native rotation " + n);
            Check(magazines.All(magazine => launchers.Count(launcher => Fits(launcher, magazine)) == 2),
                "each magazine links to two launchers in native rotation " + n);
            Check(launchers.All(launcher => magazines.Any(magazine => Fits(launcher, magazine))),
                "each launcher can use a connected magazine");
        }
    }

    static void FlightPerformance(string directory, string name)
    {
        string path = Path.Combine(directory, name + ".records.json");
        string roofPath = Path.Combine(directory, name + ".layout.json");
        using var data = JsonDocument.Parse(File.ReadAllText(path));
        var records = data.RootElement;
        bool sector = name.StartsWith("Sector", StringComparison.Ordinal);
        bool assembly = name.StartsWith("Assembly", StringComparison.Ordinal);
        bool fighter = name == "SectorFighter";
        var report = new ShipPhysics.MassReport { mass = 1000f, inertia = 30000f };
        if (sector || assembly) ApplySectorMass(records, roofPath, report);
        else
        {
            var centers = records.EnumerateArray().Select(row => {
                var cells = row.GetProperty("cells").EnumerateArray();
                return new Vector2((float)cells.Average(c => c[0].GetInt32()) + 20.5f,
                    (float)cells.Average(c => c[1].GetInt32()) + 20.5f);
            }).ToArray();
            report.comLocal = new Vector2(centers.Average(c => c.x), centers.Average(c => c.y));
        }
        float PowerLimit(JsonElement row)
        {
            if (!sector && !assembly) return 100f;
            float limit = row.GetProperty("stateOverrides").GetProperty("DeltaV_powerPercent").GetSingle();
            Check(limit > 0 && limit <= 100, row.GetProperty("name").GetString() + " valid authored power limit");
            return limit;
        }
        AddMotionThrusters(report, records, PowerLimit);
        var accelerationByAxis = new List<float>();
        var commands = new[] { new ShipPhysics.Command { fx=1 }, new ShipPhysics.Command { fx=-1 },
            new ShipPhysics.Command { fz=1 }, new ShipPhysics.Command { fz=-1 },
            new ShipPhysics.Command { torque=1 }, new ShipPhysics.Command { torque=-1 } };
        foreach (var command in commands)
        {
            ShipPhysics.PreviewAllocation(report, command, out var force, out float torque);
            Check(command.torque != 0 ? torque * command.torque > 1f
                : Vector2.Dot(force, new Vector2(command.fx,command.fz)) > 1f,
                name + " has real allocator authority in all six directions");
            if (assembly && command.torque == 0)
                accelerationByAxis.Add(Vector2.Dot(force, new Vector2(command.fx, command.fz)) / report.mass);
            if (fighter && command.torque == 0)
            {
                float minimum = command.fz > 0 ? 4.5f : 2.2f;
                float acceleration = Vector2.Dot(force, new Vector2(command.fx, command.fz)) / report.mass;
                Check(acceleration >= minimum, $"fighter acceleration toward ({command.fx}, {command.fz}) is {acceleration:F2}");
            }
            if (sector)
                Console.WriteLine($"{Path.GetFileNameWithoutExtension(roofPath)}: ({command.fx}, {command.fz}, {command.torque}) " +
                    $"mass={report.mass:F0}, force=({force.x:F0}, {force.y:F0}), acceleration={force.magnitude/report.mass:F2}, " +
                    $"angular acceleration={torque/report.inertia:F3} rad/s²; empty, healthy ship.");
        }
        if (assembly)
            Console.WriteLine($"{Path.GetFileNameWithoutExtension(path)} empty mass {report.mass:F0}, "
                + $"forward {accelerationByAxis[2]:F2}, reverse {accelerationByAxis[3]:F2}, "
                + $"east {accelerationByAxis[0]:F2}, west {accelerationByAxis[1]:F2} cells/s²");
        if (name == "AssemblyIndustrial")
        {
            ApplySectorMass(records, roofPath, report, steelStacksPerHold: 12);
            ShipPhysics.PreviewAllocation(report, new ShipPhysics.Command { fz = 1 }, out var forward, out _);
            ShipPhysics.PreviewAllocation(report, new ShipPhysics.Command { fz = -1 }, out var reverse, out _);
            Check(forward.y > 0 && reverse.y < 0, "loaded industrial ship can accelerate and brake");
            Console.WriteLine($"AssemblyIndustrial with 48 stacks of steel, mass {report.mass:F0}, "
                + $"forward {forward.y / report.mass:F2}, reverse {-reverse.y / report.mass:F2} cells/s²");
        }
        if (name == "SectorCruiser")
            CruiserAcceleration(report);
        if (name == "TrainingShip") TrainerStrafe(report);
        if (name == "PrototypeShip") FreighterLoads(path, report);
    }

    static void CruiserAcceleration(ShipPhysics.MassReport report)
    {
        // Model evenly distributed extra mass with unchanged COM and the same mass distribution.
        report.mass *= 1.2f;
        report.inertia *= 1.2f;
        foreach (var (direction, minimum) in new[] { (new Vector2(0, 1), 1.50f), (new Vector2(0, -1), 1.10f),
                     (new Vector2(1, 0), .68f), (new Vector2(-1, 0), .68f) })
        {
            ShipPhysics.PreviewAllocation(report, new ShipPhysics.Command { fx=direction.x, fz=direction.y },
                out var force, out _);
            float acceleration = Vector2.Dot(force, direction)/report.mass;
            Check(acceleration >= minimum, $"cruiser loaded acceleration toward {direction} is {acceleration:F2}");
            Console.WriteLine($"SectorCruiser: 20% distributed load, ({direction.x}, {direction.y}) "
                + $"acceleration={acceleration:F2} cells/s².");
        }
    }

    static void TrainerStrafe(ShipPhysics.MassReport report)
    {
        // Healthy engines at their production thrust. Sweep a declared COM envelope rather than
        // presenting this offline fixture as a full in-game mass/SpawnSetup calculation.
        foreach (float x in new[] { 32.5f, 33f, 33.5f })
        foreach (float z in new[] { 27f, 27.5f, 28f })
        foreach (int direction in new[] { -1, 1 })
        {
            report.comLocal = new Vector2(x, z);
            ShipPhysics.PreviewAllocation(report, new ShipPhysics.Command { fx=direction }, out var force, out float torque);
            float mainTorque = 0, rcsTorque = 0, forward = 0, reverse = 0;
            for (int i=0; i<report.thrusters.Count; i++)
            {
                var t = report.thrusters[i];
                Vector2 f = t.dir * (t.thrust * report.previewScratch[i]);
                Vector2 arm = t.localPos - report.comLocal;
                float moment = arm.x*f.y-arm.y*f.x;
                if (t.dir.x != 0) rcsTorque += moment;
                else { mainTorque += moment; if (f.y > 0) forward += f.y; else reverse -= f.y; }
            }
            Check(force.x*direction > 100f && Mathf.Abs(force.y) < Mathf.Abs(force.x)*.1f,
                "lateral command produces sideways motion with little fore/aft drift");
            Check(forward > 100f && reverse > 100f && mainTorque*rcsTorque < 0f,
                "both forward and reverse main engines counter stern RCS torque");
            Check(Mathf.Abs(torque) < Mathf.Abs(rcsTorque)*.15f,
                "main engines cancel at least 85 percent of stern RCS turning moment");
        }
        Console.WriteLine("Trainer: both strafe directions recruit forward/reverse engines across COM x=12.5..13.5, z=7..8; healthy engines, mass=1000, inertia=30000.");
    }

    static bool AssetsPresent(ref bool __result) { __result = true; return false; }

    static void Theory(Game game, Harmony harmony)
    {
        var universe = game.GetComponent<UniverseManager>();
        var quest = new Quest { id = 82, acceptanceTick = 0 };
        var run = new TutorialRunState { stage = TutorialStage.Design, quest = quest };
        universe.tutorialRun = run;
        var assetCheck = AccessTools.Method(typeof(DeltaVTutorialService), "CheckFlightAssets");
        // Isolate facility existence; exercise the actual quest signal/phase/queue logic.
        harmony.Patch(assetCheck, prefix: new HarmonyMethod(typeof(Program), nameof(AssetsPresent)));
        try
        {
            universe.QueueFrameAction(() => { });
            var actions = (List<Action>)AccessTools.Field(typeof(UniverseManager), "frameActions").GetValue(universe);
            actions.Clear();
            universe.Tutorial.Receive(quest, DeltaVTutorialService.Signal(quest, "CheckFlight"));
            Check(run.stage == TutorialStage.Design && actions.Count == 0, "flight answer cannot skip theory");
            universe.Tutorial.Receive(quest, DeltaVTutorialService.Signal(quest, "StartPractice"));
            Check(run.stage == TutorialStage.Flight && actions.Count == 1, "theory acknowledgement opens flight without construction");
            universe.Tutorial.Receive(quest, DeltaVTutorialService.Signal(quest, "StartPractice"));
            universe.Tutorial.Receive(quest, DeltaVTutorialService.Signal(quest, "DeferDesign"));
            Check(run.stage == TutorialStage.Flight && actions.Count == 1, "stale theory replies cannot replay or quit flight");
            Check(run.forwardTicks == 0 && run.lateralTicks == 0 && run.turnTicks == 0, "theory grants no practical flight credit");
            actions.Clear();
            universe.Tutorial.Ended(quest);
        }
        finally { harmony.Unpatch(assetCheck, HarmonyPatchType.Prefix, harmony.Id); }
    }

    static void Berths(string directory, bool sector = false)
    {
        AccessTools.Field(typeof(DefOfHelper), "bindingNow").SetValue(null, true);
        try { TerrainDefOf.Space = Raw<TerrainDef>(); }
        finally { AccessTools.Field(typeof(DefOfHelper), "bindingNow").SetValue(null, false); }
        var berths = sector
            ? new[] { "SectorFighter", "SectorGunboat", "SectorFrigate", "SectorDestroyer", "SectorCruiser" }
                .SelectMany(ship => new[] { ("SectorShipyard", ship, Rot4.East), ("SectorShipyard", ship, Rot4.West) })
            : new[] { ("ArrivalStation", "TrainingShip", Rot4.West), ("Shipyard", "PrototypeShip", Rot4.West),
                ("Shipyard", "TrainingShip", Rot4.East) };
        foreach (var pair in berths)
        {
            var host = new XmlDocument(); host.Load(Path.Combine(directory, sector ? "Sector/Stations" : "Tutorial", pair.Item1 + ".xml"));
            var ship = new XmlDocument(); ship.Load(Path.Combine(directory, sector ? "Sector/Craft" : "Tutorial", pair.Item2 + ".xml"));
            HashSet<IntVec3> Hull(XmlDocument doc) => doc.SelectNodes("/MapPrefab/foundations/li/pos")
                .Cast<XmlNode>().Select(n => IntVec3.FromString(n.InnerText)).ToHashSet();
            var hostHull = Hull(host); var shipHull = Hull(ship);
            if (pair.Item1 == "ArrivalStation")
            {
                Check(hostHull.Count == 0, "colony wreck has orbital platform rather than gravship substructure");
                foreach (XmlNode row in host.SelectNodes("/MapPrefab/prefab/terrain/OrbitalPlatform/rects/li"))
                {
                    var numbers = row.InnerText.Trim('(', ')').Split(',').Select(int.Parse).ToArray();
                    foreach (var c in new CellRect(numbers[0], numbers[1], numbers[2]-numbers[0]+1, numbers[3]-numbers[1]+1)) hostHull.Add(c);
                }
                Check(hostHull.Count != 0, "colony wreck has an actual platform footprint");
                var names = host.SelectNodes("/MapPrefab/thingStates/li/def").Cast<XmlNode>().Select(n => n.InnerText).ToHashSet();
                Check(names.Contains("Ship_Beam") && names.Contains("Ship_Reactor") && names.Contains("Wall") && !names.Contains("DeltaV_DockingPort")
                    && !names.Contains("PilotConsole") && !names.Contains("SmallThruster") && !names.Contains("Ship_Engine")
                    && !names.Contains("Ship_ComputerCore") && !names.Contains("Ship_SensorCluster"), "looted interstellar ship equipment contract");
            }
            (IntVec3, Rot4) Port(XmlDocument prefab, Rot4 facing, bool wreck = false)
            {
                var states = prefab.SelectNodes("/MapPrefab/thingStates/li").Cast<XmlNode>();
                IntVec3 Position(XmlNode entry) => IntVec3.FromString(entry["pos"].InnerText);
                var port = wreck ? states.Where(n => n["def"].InnerText == "Door").OrderByDescending(n => Position(n).x).First()
                    : states.Single(n => n["def"].InnerText == "DeltaV_DockingPort" && int.Parse(n["rotation"].InnerText) == facing.AsInt);
                return (Position(port), facing);
            }
            bool westTutorialBerth = pair.Item1 == "Shipyard" && pair.Item3 == Rot4.East;
            var hostPort = Port(host, sector ? Rot4.North : pair.Item3.Opposite, pair.Item1 == "ArrivalStation");
            var shipPort = Port(ship, pair.Item3);
            if (sector)
            {
                shipHull = shipHull.Select(c => PrefabUtility.GetAdjustedLocalPosition(c, pair.Item3)).ToHashSet();
                shipPort = (PrefabUtility.GetAdjustedLocalPosition(shipPort.Item1, pair.Item3), Rot4.South);
            }
            var offset = new IntVec3(westTutorialBerth ? 40 : 12, 0, 12);
            var sourceRoot = new IntVec3(shipHull.Min(c => c.x), 0, shipHull.Min(c => c.z));
            var landing = DeltaVTutorialService.BerthPortCell(hostPort.Item1 + offset, hostPort.Item2)
                - (shipPort.Item1 - sourceRoot);
            var placed = shipHull.Select(c => c - sourceRoot + landing).ToHashSet();
            var stationary = hostHull.Select(c => c + offset).ToHashSet();
            Check(!placed.Overlaps(stationary), pair + " berth hulls do not overlap");
            Check(!placed.Any(c => GenAdj.CardinalDirections.Any(d => stationary.Contains(c + d))), pair + " no adjacent foundations between ships");
            var map = Raw<Map>(); map.info = new MapInfo { Size = new IntVec3(placed.Concat(stationary).Max(c => c.x) + 15, 1,
                placed.Concat(stationary).Max(c => c.z) + 15) };
            map.cellIndices = new CellIndices(map); map.thingGrid = new ThingGrid(map); map.terrainGrid = new TerrainGrid(map);
            Array.Fill(map.terrainGrid.topGrid, TerrainDefOf.Space);
            var foundation = Raw<TerrainDef>(); foundation.isFoundation = true;
            foreach (var cell in placed) map.terrainGrid.foundationGrid[map.cellIndices.CellToIndex(cell)] = foundation;
            foreach (var cell in stationary)
                if (pair.Item1 == "ArrivalStation") map.terrainGrid.topGrid[map.cellIndices.CellToIndex(cell)] = Raw<TerrainDef>();
                else map.terrainGrid.foundationGrid[map.cellIndices.CellToIndex(cell)] = foundation;
            var channel = new List<IntVec3>();
            var placedPort = shipPort.Item1 - sourceRoot + landing;
            if (pair.Item1 != "ArrivalStation")
                Check(Building_DockingPort.TryFindChannel(map, hostPort.Item1 + offset, hostPort.Item2, 8, channel, out var yardFace)
                    && yardFace == placedPort && channel.Count == 3, pair + " yard port reaches opposing ship port");
            Check(Building_DockingPort.TryFindChannel(map, placedPort, shipPort.Item2, 8, channel, out var face)
                && face == hostPort.Item1 + offset && channel.Count == 3, pair + " ship port reaches host door across three vacuum cells");
            Check(channel.All(c => map.terrainGrid.FoundationAt(c) == null), pair + " passage contains no foundation");
            if (pair.Item1 == "ArrivalStation")
            {
                Current.Game.Maps.Add(map);
                var port = Raw<Building_DockingPort>(); var door = Raw<Building_Door>();
                Set(port, "mapIndexOrState", (sbyte)(Current.Game.Maps.Count - 1));
                Set(door, "mapIndexOrState", (sbyte)(Current.Game.Maps.Count - 1));
                Set(port, "positionInt", placedPort); Set(port, "rotationInt", shipPort.Item2);
                Set(door, "positionInt", hostPort.Item1 + offset);
                Set(port, "channelFace", face);
                for (int n = 0; n < 4; n++)
                {
                    Set(door, "rotationInt", new Rot4(n));
                    Check(DeltaVTutorialService.BerthConnected(port, door), "ordinary door visual rotation cannot break boarding berth");
                }
                Set(port, "channelFace", IntVec3.Invalid);
                Check(!DeltaVTutorialService.BerthConnected(port, door), "retracted trainer passage is not a usable arrival berth");
                Current.Game.Maps.Remove(map);
            }
            var hostSize = IntVec2.FromString(host.SelectSingleNode("/MapPrefab/prefab/size").InnerText);
            var shipSize = IntVec2.FromString(ship.SelectSingleNode("/MapPrefab/prefab/size").InnerText);
            var clearance = ShipPocketMapFactory.CompactSize(new IntVec2(hostSize.x + DeltaVTutorialService.BerthGap + shipSize.x,
                Math.Max(hostSize.z, shipSize.z)));
            if (pair.Item1 == "Shipyard" && !westTutorialBerth)
                Check(placed.All(c => c.x < clearance.x && c.z < clearance.z), "gift berth fits the real shipyard map");
        }
    }

    static int shownBriefings;
    static bool CountBriefing() { shownBriefings++; return false; }
    static int grantedCommunicators;
    static bool CountCommunicatorGrant() { grantedCommunicators++; return false; }

    static void Comms(Game game, Harmony harmony)
    {
        harmony.CreateClassProcessor(typeof(Patch_TutorialComms)).Patch();
        harmony.CreateClassProcessor(typeof(Patch_TutorialCandidateCrew)).Patch();
        Check(Harmony.GetPatchInfo(AccessTools.Method(typeof(GameInitData), nameof(GameInitData.PrepForMapGen))).Prefixes
            .Any(p => p.PatchMethod.DeclaringType == typeof(Patch_TutorialCandidateCrew)), "candidate capture binds before native optional-pawn removal");
        XmlNode layerXml = sourceApparelLayers["DeltaV_ExternalAccessory"];
        XmlNode communicatorXml = sourceDefs["DeltaV_PortableCommunicator"];
        Check(layerXml["label"].InnerText == "external accessory" && layerXml["drawOrder"].InnerText == "350"
            && communicatorXml.SelectSingleNode("apparel/bodyPartGroups[not(li)]") != null
            && communicatorXml.SelectSingleNode("smeltable[text()='false']") != null
            && communicatorXml.SelectSingleNode("apparel/layers/li[1][text()='Belt']") != null
            && communicatorXml.SelectSingleNode("apparel/layers/li[text()='DeltaV_ExternalAccessory']") != null
            && communicatorXml.SelectSingleNode("apparel/layers/li[last()][text()='DeltaV_ExternalAccessory']") != null
            && communicatorXml.SelectSingleNode("apparel/wornGraphicPath") == null
            && communicatorXml.SelectSingleNode("comps/li[@Class='DeltaV.CompProperties_PortableCommunicator']") != null
            && communicatorXml.SelectSingleNode("graphicData/texPath").InnerText == "Things/Item/DeltaV_PortableCommunicator",
            "portable communicator uses the non-smeltable empty-body gear-safe external-accessory contract");
        var shippedLayer = Raw<ApparelLayerDef>(); shippedLayer.defName = "DeltaV_ExternalAccessory";
        var shippedCommunicator = Raw<ThingDef>(); shippedCommunicator.defName = "DeltaV_PortableCommunicator";
        DeltaVDefOf.DeltaV_ExternalAccessory = shippedLayer;
        DeltaVDefOf.DeltaV_PortableCommunicator = shippedCommunicator;
        var universe = game.GetComponent<UniverseManager>();
        var previous = universe.tutorialRun;
        var map = Raw<Map>(); map.info = new MapInfo { Size = new IntVec3(20, 1, 20) };
        map.gameConditionManager = new GameConditionManager(map); game.Maps.Add(map);
        var console = Raw<Building_CommsConsole>();
        console.def = Raw<ThingDef>(); console.def.size = new IntVec2(3, 2);
        console.def.hasInteractionCell = true; console.def.interactionCellOffset = IntVec3.South;
        Set(console, "mapIndexOrState", (sbyte)(game.Maps.Count - 1)); Set(console, "positionInt", new IntVec3(5, 0, 5));
        Set(console, "rotationInt", Rot4.North);
        var power = new CompPowerTrader { parent = console }; Set(console, "powerComp", power); Set(power, "powerOnInt", true);
        var captain = Raw<Pawn>(); Set(captain, "positionInt", console.InteractionCell);
        captain.def = Raw<ThingDef>(); captain.def.defName = "Human"; captain.thingIDNumber = 9701;
        AccessTools.Field(typeof(DefOfHelper), "bindingNow").SetValue(null, true);
        try { JobDefOf.UseCommsConsole = new JobDef(); }
        finally { AccessTools.Field(typeof(DefOfHelper), "bindingNow").SetValue(null, false); }
        captain.jobs = new Verse.AI.Pawn_JobTracker(captain);
        captain.jobs.curJob = new Verse.AI.Job(JobDefOf.UseCommsConsole, console);
        var faction = new Faction();
        var run = new TutorialRunState { quest = new Quest(), stage = TutorialStage.Welcome, mentors = faction, comms = console };
        run.colonists.Add(captain); universe.tutorialRun = run;
        var display = AccessTools.Method(typeof(DeltaVTutorialService), "ShowBriefing");
        var grant = AccessTools.Method(typeof(DeltaVTutorialService), "GrantPortableCommunicator");
        harmony.Patch(display, prefix: new HarmonyMethod(typeof(Program), nameof(CountBriefing)));
        harmony.Patch(grant, prefix: new HarmonyMethod(typeof(Program), nameof(CountCommunicatorGrant)));
        try
        {
            shownBriefings = 0;
            grantedCommunicators = 0;
            Check(universe.Tutorial.CanShowOpeningNote(captain), "opening note appears on the captain before first contact");
            Check(!universe.Tutorial.CanShowOpeningNote(Raw<Pawn>()), "opening note does not appear on another pawn");
            Check(!universe.Tutorial.ReceiveComms(new Faction(), captain, DeltaVCommsSource.ExternalConsole, console)
                && run.stage == TutorialStage.Welcome, "unrelated faction call cannot advance the course");
            Set(power, "powerOnInt", false);
            Check(!universe.Tutorial.ReceiveComms(faction, captain, DeltaVCommsSource.ExternalConsole, console),
                "unpowered console rejects first contact");
            Set(power, "powerOnInt", true);
            Set(captain, "positionInt", new IntVec3(1, 0, 1));
            Check(!universe.Tutorial.ReceiveComms(faction, captain, DeltaVCommsSource.ExternalConsole, console),
                "caller must reach the console interaction cell");
            Set(captain, "positionInt", console.InteractionCell);
            faction.TryOpenComms(captain);
            Check(run.stage == TutorialStage.Inquiry && shownBriefings == 1, "native faction call routes to the tutorial inquiry");
            Check(!universe.Tutorial.CanShowOpeningNote(captain), "opening note disappears after first contact");
            universe.Tutorial.Receive(run.quest, DeltaVTutorialService.Signal(run.quest, "AskPurpose"));
            Check(run.stage == TutorialStage.Briefing && grantedCommunicators == 1,
                "ending first contact grants the communicator before opening the explanation");
            Check(!universe.Tutorial.ReceiveComms(faction, Raw<Pawn>(), DeltaVCommsSource.ExternalConsole, console),
                "an unrelated pawn cannot impersonate a player caller");

            var communicatorDef = DeltaVDefOf.DeltaV_PortableCommunicator;
            var communicator = Raw<Apparel>(); communicator.def = communicatorDef; communicator.thingIDNumber = 9702;
            communicator.stackCount = 1;
            captain.apparel = new Pawn_ApparelTracker(captain);
            communicator.holdingOwner = captain.apparel.GetDirectlyHeldThings();
            captain.apparel.WornApparel.Add(communicator);
            Check(communicator.ParentHolder == captain.apparel, "fixture wears the portable communicator");
            run.stage = TutorialStage.Flight;
            Check(universe.Tutorial.ReceiveComms(faction, captain, DeltaVCommsSource.InternalCommunicator, communicator)
                && shownBriefings == 2, "internal communicator reopens the current tutorial stage");
            Check(!universe.Tutorial.ReceiveComms(faction, captain, DeltaVCommsSource.InternalCommunicator, console),
                "internal source requires the actually worn communicator");
            Check(universe.Tutorial.ReceiveComms(faction, captain, DeltaVCommsSource.ExternalConsole, console)
                && shownBriefings == 3, "console calls also reopen later tutorial stages");

            var externalLayer = DeltaVDefOf.DeltaV_ExternalAccessory;
            var beltLayer = Raw<ApparelLayerDef>(); beltLayer.defName = "Belt";
            var external = Raw<ThingDef>(); external.apparel = new ApparelProperties
                { layers = new List<ApparelLayerDef> { beltLayer, externalLayer }, bodyPartGroups = new List<BodyPartGroupDef>() };
            var ordinary = Raw<ThingDef>(); ordinary.apparel = new ApparelProperties
                { layers = new List<ApparelLayerDef> { Raw<ApparelLayerDef>() }, bodyPartGroups = new List<BodyPartGroupDef>() };
            var grouped = Raw<ThingDef>(); grouped.apparel = new ApparelProperties
                { layers = new List<ApparelLayerDef> { externalLayer }, bodyPartGroups = new List<BodyPartGroupDef> { Raw<BodyPartGroupDef>() } };
            var postfix = AccessTools.Method(typeof(Patch_ExternalAccessoryHasPartsToWear), "Postfix");
            object[] externalArgs = { external, false }; postfix.Invoke(null, externalArgs);
            object[] ordinaryArgs = { ordinary, false }; postfix.Invoke(null, ordinaryArgs);
            object[] groupedArgs = { grouped, false }; postfix.Invoke(null, groupedArgs);
            Check((bool)externalArgs[1] && !(bool)ordinaryArgs[1] && !(bool)groupedArgs[1],
                "only empty-body external accessories bypass the native body-part check");
            Check(external.apparel.layers.Contains(beltLayer) && external.apparel.LastLayer == externalLayer
                && external.apparel.bodyPartGroups.Count == 0,
                "portable communicator is classified as equipment without changing its external-accessory last layer");
            var body = new BodyDef { defName = "ExternalAccessoryFixtureBody" };
            DefDatabase<BodyDef>.Add(body);
            ApparelProperties.ResetStaticData();
            Check(ApparelUtility.CanWearTogether(external, external, body),
                "empty-body external accessories can be worn together");
        }
        finally
        {
            harmony.Unpatch(display, HarmonyPatchType.Prefix, harmony.Id);
            harmony.Unpatch(grant, HarmonyPatchType.Prefix, harmony.Id);
            universe.tutorialRun = previous; game.Maps.Remove(map);
        }
    }

    sealed class SavedPose : IExposable
    {
        internal SpacePose pose;
        public void ExposeData() => pose.ExposeData();
    }

    static void InitializeOrbitFixture(Game game)
    {
        var layer = Raw<PlanetLayer>();
        var tiles = AccessTools.Field(typeof(PlanetLayer), "tileIDToNeighbors_offsets");
        object array = Activator.CreateInstance(tiles.FieldType);
        // The fixture only needs TilesCount. The 1.7 Unity stubs rename this backing field.
        var length = AccessTools.Field(tiles.FieldType, "m_Length") ?? AccessTools.Field(tiles.FieldType, "_length");
        length.SetValue(array, 1);
        tiles.SetValue(layer, array);
        AccessTools.Field(typeof(OrbitSphere), "cachedWorld").SetValue(null, game.World);
        AccessTools.Field(typeof(OrbitSphere), "cachedLayer").SetValue(null, layer);
        ((Dictionary<PlanetLayer, float>)AccessTools.Field(typeof(OrbitSphere), "RadiusByLayer").GetValue(null))[layer] = 100000;
        ((Dictionary<PlanetLayer, float>)AccessTools.Field(typeof(OrbitSphere), "WorldPerCellByLayer").GetValue(null))[layer] = 1;
    }

    static void CourseClearance(Game game)
    {
        InitializeOrbitFixture(game);
        foreach (int edge in new[] { 150, 250, 400, 600 })
        foreach (float angle in new[] { 0f, 1.17f, -2.4f })
        foreach (int clearance in new[] { 100, 286, 500 })
        foreach (float archiveRadius in new[] { 300f, 1200f, 2400f })
        {
            var homeMap = Raw<Map>(); homeMap.info = new MapInfo { Size = new IntVec3(edge, 1, edge + 50) };
            var home = new MapSpaceObject(1001, homeMap, new SpacePose(Vector3.forward, angle))
                { baseTag = SpaceObjectTag.Container | SpaceObjectTag.GravityRegion };
            var map = Raw<Map>(); map.info = new MapInfo { Size = new IntVec3(69, 1, 45) };
            var shipPort = new IntVec3(12, 0, 30);
            var berth = DeltaVTutorialService.BerthPortCell(new IntVec3(edge - 14, 0, 68), Rot4.East);
            var staged = new MapSpaceObject(1003, map, DeltaVTutorialService.CourseBerthPose(home, map, shipPort, berth));
            Vector3 stagedPort = SpaceTransform.MapPointToUniverse(staged, map, new Vector2(shipPort.x + .5f, shipPort.z + .5f));
            Vector3 destination = SpaceTransform.MapPointToUniverse(home, homeMap, new Vector2(berth.x + .5f, berth.z + .5f));
            Check(OrbitSphere.ArcCells(stagedPort, destination) < .01f
                && Mathf.Abs(SpaceTransform.WrapAngle(staged.pose.angle - home.pose.angle)) < .001f,
                "tutorial ship spawns aligned with the hard-dock berth before the transfer");
            var frame = new MapSpaceObject(1002, map, home.pose);
            var area = CellRect.WholeMap(map).ExpandedBy(clearance);
            Check(OrbitalWorkService.IntersectsGravity(frame, CellRect.WholeMap(map), home), "coincident course intersects its tagged home map");
            frame.pose = DeltaVTutorialService.CoursePose(home.pose, homeMap.Size, map.Size, clearance, archiveRadius, 180f, 0);
            Check(!OrbitalWorkService.IntersectsGravity(frame, area, home), "course and approach margin outside actual colony rectangle");
            float parkingRadius = new Vector2(homeMap.Size.x, homeMap.Size.z).magnitude * .5f + clearance;
            for (int bearing = 0; bearing < 8; bearing++)
            {
                var parked = SpaceTransform.RigidPointPose(home.pose,
                    SpaceTransform.Rotate(new Vector2(parkingRadius, 0f), bearing * Mathf.PI / 4f), 0f);
                Check(OrbitSphere.ArcCells(parked.position, frame.pose.position) > archiveRadius,
                    "large ship parked anywhere around home leaves tutorial beyond archive radius");
            }
            var saved = frame.pose;
            Vector3 point = SpaceTransform.MapPointToUniverse(frame, map, new Vector2(20, 25));
            foreach (SpaceObject focus in new SpaceObject[] { home, frame, home, frame })
            {
                Vector2 display = SpaceTransform.UniverseToFocused(focus, point);
                Check(OrbitSphere.ArcCells(point, SpaceTransform.FocusedToUniverse(focus, display)) < .04f,
                    "focus switch only changes display coordinates");
                Check(SpaceTransform.UniverseToFocused(focus, focus.pose.position).magnitude < .01f
                    && Mathf.Abs(SpaceTransform.UniverseAngleToFocused(focus, focus.pose.angle)) < .001f,
                    "focused origin and angle remain identity");
            }
            Check(frame.pose.direction.Equals(saved.direction) && frame.pose.angle == saved.angle
                && frame.pose.velocity == Vector2.zero, "display queries preserve absolute stationary course pose");
            var wrapper = new SavedPose { pose = saved };
            var xml = new XmlDocument(); xml.LoadXml(Scribe.saver.DebugOutputFor(wrapper));
            string path = Path.GetTempFileName();
            try
            {
                File.WriteAllText(path, "<root><pose>" + xml.DocumentElement.InnerXml + "</pose></root>");
                Scribe.loader.InitLoading(path); Scribe.EnterNode("pose");
                var loaded = new SavedPose(); loaded.ExposeData(); Scribe.ExitNode(); Scribe.loader.FinalizeLoading();
                frame.pose = loaded.pose;
                Check(frame.pose.direction.Equals(saved.direction) && !OrbitalWorkService.IntersectsGravity(frame, area, home),
                    "native Scribe retains location and colony clearance");
            }
            finally { Scribe.ForceStop(); File.Delete(path); }
        }
    }

    static void FlightEvidence()
    {
        var run = new TutorialRunState();
        var all = new ShipPhysics.Command { fx=1, fz=1, torque=1 };
        DeltaVTutorialService.RecordFlightInput(run, all, Vector2.zero, 0f);
        Check(run.forwardTicks == 0 && run.lateralTicks == 0 && run.turnTicks == 0, "input without real propulsion earns no flight evidence");
        DeltaVTutorialService.RecordFlightInput(run, default, Vector2.one, 100f);
        Check(run.forwardTicks == 0 && run.lateralTicks == 0 && run.turnTicks == 0, "passive effects without player commands earn no evidence");
        for (int i=0;i<45;i++) DeltaVTutorialService.RecordFlightInput(run, all, Vector2.one, 100f);
        Check(run.forwardTicks == 30 && run.lateralTicks == 30 && run.turnTicks == 30, "real observations saturate at required game ticks");
    }

    static ThingDef CreateSteel()
    {
        var steel = Raw<ThingDef>(); steel.defName = "Steel"; steel.category = ThingCategory.Item; steel.thingClass = typeof(Thing);
        steel.stackLimit = 75; steel.comps = new List<CompProperties>();
        DefDatabase<ThingDef>.Add(steel);
        return steel;
    }

    static void SalvageDeck(string path)
    {
        var steel = CreateSteel();
        var xml = new XmlDocument(); xml.Load(path);
        var nodes = xml.SelectNodes("/MapPrefab/thingStates/li").Cast<XmlNode>().ToList();
        Check(nodes.Count == 1 && nodes[0]["def"].InnerText == "Steel", "the platform contains only the loose steel");
        Check(xml.SelectSingleNode("/MapPrefab/foundations/li[pos='" + nodes[0]["pos"].InnerText + "']") != null,
            "the salvage stack sits directly on a foundation cell");
        var entries = nodes.Select(n => new MapPrefabThingEntry { def = steel,
                stateXml = n["state"]["saveable"].OuterXml }).ToList();
        var things = MapPrefabThingState.Instantiate(entries, "salvage deck cargo", null);
        Check(things.Single(t => t.def == steel).stackCount == 75, "real salvage stock survives Scribe with the requested quantity");
    }

    static void State(Game game)
    {
        var universe = new UniverseManager(game);
        game.components.Add(universe);
        Quest quest = new Quest { id = 81, acceptanceTick = 0 };
        var run = new TutorialRunState { stage = TutorialStage.Welcome };
        universe.tutorialRun = run;
        universe.Tutorial.RegisterQuest(quest);
        Check(run.quest == quest, "bind one quest");
        bool rejected = false;
        try { universe.Tutorial.RegisterQuest(new Quest()); } catch (InvalidOperationException) { rejected = true; }
        Check(rejected, "reject duplicate registration");
        universe.Tutorial.Receive(new Quest { id = 81 }, DeltaVTutorialService.Signal(quest, "AcceptWelcome"));
        Check(run.stage == TutorialStage.Welcome, "reject same-id wrong quest instance");
        universe.Tutorial.Receive(quest, DeltaVTutorialService.Signal(quest, "StartFlight"));
        Check(run.stage == TutorialStage.Welcome, "reject future-phase answer");
        universe.Tutorial.Receive(quest, DeltaVTutorialService.Signal(quest, "AcceptWelcome"));
        Check(run.stage == TutorialStage.Welcome, "welcome acknowledgement waits for actual communication");
        int actions = ((List<Action>)AccessTools.Field(typeof(UniverseManager), "frameActions").GetValue(universe))?.Count ?? 0;
        universe.Tutorial.Receive(quest, DeltaVTutorialService.Signal(quest, "AcceptWelcome"));
        universe.Tutorial.Receive(quest, DeltaVTutorialService.Signal(quest, "DeferWelcome"));
        Check(run.stage == TutorialStage.Welcome, "repeated acknowledgement and defer keep arrival open");
        universe.Tutorial.Receive(quest, DeltaVTutorialService.Signal(quest, "DeferWelcome"));
        Check(run.stage == TutorialStage.Welcome && universe.Tutorial.Active, "postponing contact keeps tutorial active");
        Check((((List<Action>)AccessTools.Field(typeof(UniverseManager), "frameActions").GetValue(universe))?.Count ?? 0) == actions,
            "duplicate answer does not enqueue another dialog");
        var comms = Raw<Building_CommsConsole>(); comms.def = Raw<ThingDef>(); comms.def.defName = "CommsFixture"; comms.thingIDNumber = 9401;
        var berth = Raw<Building_Door>(); berth.def = Raw<ThingDef>(); berth.def.defName = "PortFixture"; berth.thingIDNumber = 9402;
        var rangePort = Raw<Building_DockingPort>(); rangePort.def = Raw<ThingDef>(); rangePort.def.defName = "RangePortFixture"; rangePort.thingIDNumber = 9403;
        foreach (TutorialStage stage in Enum.GetValues<TutorialStage>())
        {
            var saved = new TutorialRunState { stage = stage, quest = quest, trainingShipId = 400, salvageObjectId = 401,
                forwardTicks = 17, lateralTicks = 30, turnTicks = 4, recoveryDocked = true, comms = comms, berthDoor = berth,
                rangeConsole = comms, rangeTarget = berth, rangePort = rangePort, portableCommunicatorGranted = true };
            string xml = Scribe.saver.DebugOutputFor(saved);
            string tmp = Path.GetTempFileName();
            try
            {
                var document = new XmlDocument();
                document.LoadXml(xml);
                File.WriteAllText(tmp, "<root><run>" + document.DocumentElement.InnerXml + "</run></root>");
                Scribe.loader.InitLoading(tmp);
                TutorialRunState loaded = null;
                Scribe_Deep.Look(ref loaded, "run");
                ((LoadedObjectDirectory)AccessTools.Field(typeof(CrossRefHandler), "loadedObjectDirectory")
                    .GetValue(Scribe.loader.crossRefs)).RegisterLoaded(quest);
                ((LoadedObjectDirectory)AccessTools.Field(typeof(CrossRefHandler), "loadedObjectDirectory")
                    .GetValue(Scribe.loader.crossRefs)).RegisterLoaded(comms);
                ((LoadedObjectDirectory)AccessTools.Field(typeof(CrossRefHandler), "loadedObjectDirectory")
                    .GetValue(Scribe.loader.crossRefs)).RegisterLoaded(berth);
                ((LoadedObjectDirectory)AccessTools.Field(typeof(CrossRefHandler), "loadedObjectDirectory")
                    .GetValue(Scribe.loader.crossRefs)).RegisterLoaded(rangePort);
                Scribe.loader.FinalizeLoading();
                Check(loaded.stage == stage && loaded.quest == quest, "native Scribe stage + quest ref " + stage);
                Check(loaded.colonists != null && loaded.caskets != null, "empty collections survive Scribe " + stage);
                Check(loaded.comms == comms && loaded.berthDoor == berth, "native Scribe resolves exact comms and berth roles " + stage);
                Check(loaded.rangeConsole == comms && loaded.rangeTarget == berth && loaded.rangePort == rangePort, "native Scribe resolves range roles " + stage);
                Check(loaded.trainingShipId == 400 && loaded.salvageObjectId == 401 && loaded.forwardTicks == 17 && loaded.lateralTicks == 30
                    && loaded.turnTicks == 4 && loaded.recoveryDocked && loaded.portableCommunicatorGranted,
                    "flight, docking and communicator evidence survives Scribe " + stage);
            }
            finally { Scribe.ForceStop(); File.Delete(tmp); }
        }
        universe.Tutorial.Ended(new Quest { id = 81 });
        Check(run.stage == TutorialStage.Welcome, "unrelated quest cleanup cannot end tutorial");
        Current.Game = Raw<Game>();
        Current.Game.components = new List<GameComponent>();
        Check(!universe.Tutorial.Active, "previous game's tutorial is inactive after changing games");
        Current.Game = game;
        var recoveryMap = Raw<Map>();
        var recovery = new MapSpaceObject(401, recoveryMap, new SpacePose(Vector3.forward, 0f));
        universe.objects.Add(recovery);
        Set(universe, "objectById", null);
        run.stage = TutorialStage.Flight;
        run.trainingShipId = 400;
        run.salvageObjectId = recovery.objectId;
        run.recoveryDocked = false;
        var trainer = new DriveSubject(0, run.trainingShipId);
        Check(universe.Missions.BeginDock(trainer, Raw<Map>()) == null
            && universe.Missions.BeginDock(new DriveSubject(0, 399), recoveryMap) == null, "only the designated trainer and wreck qualify");
        var commit = universe.Missions.BeginDock(trainer, recoveryMap);
        Check(commit != null, "the designated trainer may prepare recovery before the salvage stage");
        Check(!run.recoveryDocked, "preparing an authorized early hard dock does not complete it");
        commit();
        Check(run.recoveryDocked, "the actual successful-dock callback records recovery before the salvage stage");
        universe.objects.Remove(recovery);
        Set(universe, "objectById", null);
        Check(run.recoveryDocked && universe.ObjectById(run.salvageObjectId) == null,
            "early recovery evidence survives retirement of the consumed wreck object");
        universe.Tutorial.Ended(quest);
        Check(run.stage == TutorialStage.Ended && !universe.Tutorial.Active, "cleanup deactivates and releases targets");
        Check(!universe.Tutorial.Targets.Any(), "ended tutorial does not pin maps");
    }

    static int drawCalls;
    static bool CountDraw() { drawCalls++; return false; }

    static void FocusThread(Game game, Harmony harmony)
    {
        // Intercept only the graphics boundary; run the actual focus prefix and native thread test.
        var draw = AccessTools.Method(typeof(MapDrawer), nameof(MapDrawer.RegenerateEverythingNow));
        harmony.Patch(draw, prefix: new HarmonyMethod(typeof(Program), nameof(CountDraw)));
        var threadField = AccessTools.Field(typeof(UnityData), "mainThreadId");
        UnityDataInitializer.initializing = true;
        int previousThread = (int)threadField.GetValue(null);
        UnityDataInitializer.initializing = false;
        threadField.SetValue(null, System.Threading.Thread.CurrentThread.ManagedThreadId);
        var runtime = new MapRuntime(game);
        game.components.Add(runtime);
        var map = Raw<Map>();
        map.info = new MapInfo { Size = new IntVec3(30, 1, 30) };
        map.mapDrawer = Raw<MapDrawer>();
        game.Maps.Add(map);
        UniverseManager universe = game.GetComponent<UniverseManager>();
        var obj = new MapSpaceObject(991, map, default);
        universe.objects.Add(obj);
        var prefix = AccessTools.Method(typeof(Patch_Game_CurrentMapFocus), "Prefix");
        try
        {
            Exception workerError = null;
            bool allowed = false;
            var worker = new System.Threading.Thread(() =>
            {
                try { allowed = (bool)prefix.Invoke(null, new object[] { game, map, null }); }
                catch (Exception ex) { workerError = ex; }
            });
            worker.Start();
            worker.Join();
            if (workerError != null) throw workerError;
            Check(allowed && drawCalls == 0, "background new-game focus never touches the graphics boundary");
            Check((bool)prefix.Invoke(null, new object[] { game, map, null }) && drawCalls == 0,
                "main-thread focus leaves dirty sections to the draw pipeline");
            prefix.Invoke(null, new object[] { game, map, null });
            Check(drawCalls == 0, "repeated runtime focus never forces a full mesh rebuild");
        }
        finally
        {
            universe.objects.Remove(obj);
            game.Maps.Remove(map);
            game.components.Remove(runtime);
            threadField.SetValue(null, previousThread);
            harmony.Unpatch(draw, HarmonyPatchType.Prefix, harmony.Id);
        }
    }

    static void Caskets(string prefabPath)
    {
        var def = Raw<ThingDef>();
        def.defName = "Ship_CryptosleepCasket";
        def.category = ThingCategory.Building;
        def.thingClass = typeof(Building_CryptosleepCasket);
        def.stackLimit = 1;
        def.comps = new List<CompProperties>();
        DefDatabase<ThingDef>.Add(def);
        var xml = new XmlDocument();
        xml.Load(prefabPath);
        var entries = xml.SelectNodes("/MapPrefab/thingStates/li[def='Ship_CryptosleepCasket']").Cast<XmlNode>()
            .Select(n => new MapPrefabThingEntry { def = def, stateXml = n["state"]["saveable"].OuterXml }).ToList();
        var first = MapPrefabThingState.Instantiate(entries, "tutorial caskets", null);
        var second = MapPrefabThingState.Instantiate(entries, "tutorial caskets repeated", null);
        Check(first.Count == 6 && second.Count == 6, "all six original crew caskets survive native batch Scribe");
        Check(first.Concat(second).OfType<Building_CryptosleepCasket>().All(c => c.GetDirectlyHeldThings() != null && !c.HasAnyContents),
            "all native casket ThingOwners are initialized and empty");
        Check(first.Concat(second).Select(c => c.ThingID).Distinct().Count() == 12, "repeated prefab caskets have distinct IDs");
    }

    static void Paths()
    {
        string root = Path.Combine(Path.GetTempPath(), "TutorialRegression");
        Check(MapPrefab.ResolveWithin(root, "ArrivalStation.xml") == Path.Combine(root, "ArrivalStation.xml"), "valid content path");
        foreach (string bad in new[] { "", "../escape.xml", "C:/absolute.xml" })
        {
            bool rejected = false;
            try { MapPrefab.ResolveWithin(root, bad); } catch (ArgumentException) { rejected = true; }
            Check(rejected, "reject invalid content path " + bad);
        }
    }

    static int goodwillEvents, goodwillDelta;
    static bool CaptureGoodwill(int goodwillChange)
    { goodwillEvents++; goodwillDelta += goodwillChange; return false; }
    static bool FixtureFoundation(TerrainDef __instance, ref bool __result)
    { __result = __instance.isFoundation; return false; }
    static bool storageCellUsable = true;
    static bool FixtureStoreCell(ref bool __result) { __result = storageCellUsable; return false; }
    sealed class SteelFilter : ThingFilter
    {
        // The fixture contains only plain steel, with no quality, HP or DLC-specific book filters.
        public override bool Allows(Thing t) => Allows(t.def);
    }

    sealed class ConsoleSave : IExposable
    {
        internal CompDeltaVPilotConsole console = new CompDeltaVPilotConsole();
        public void ExposeData() => console.PostExposeData();
    }

    static void PublicFacilities(Game game, Harmony harmony)
    {
        AccessTools.Field(typeof(DefOfHelper), "bindingNow").SetValue(null, true);
        var language = Raw<LoadedLanguage>(); Set(language, "dataIsLoaded", true);
        language.keyedReplacements = new Dictionary<string, LoadedLanguage.KeyedReplacement>();
        foreach (string key in new[] { "DeltaV_PublicFacility_NoClaim", "DeltaV_PublicFacility_NoConstruction",
            "DeltaV_Range_NoAccess", "DeltaV_Range_EntranceUnavailable", "DeltaV_Range_TargetUnavailable" })
            language.keyedReplacements[key] = new LoadedLanguage.KeyedReplacement { key = key, value = key };
        LanguageDatabase.activeLanguage = language;
        var dlcGate = AccessTools.PropertyGetter(typeof(TerrainDef), nameof(TerrainDef.IsSubstructure));
        harmony.Patch(dlcGate, prefix: new HarmonyMethod(typeof(Program), nameof(FixtureFoundation)));
        foreach (Type type in typeof(PublicFacility).Assembly.GetTypes()
            .Where(t => t.Name.StartsWith("Patch_PublicFacility", StringComparison.Ordinal)))
        { harmony.CreateClassProcessor(type).Patch(); checks++; }
        var player = new Faction { def = new FactionDef { isPlayer = true } };
        var ally = new Faction { def = new FactionDef() };
        var relation = new FactionRelation { other = player, kind = FactionRelationKind.Ally, baseGoodwill = 100 };
        Set(ally, "relations", new List<FactionRelation> { relation });
        Set(player, "relations", new List<FactionRelation> { new FactionRelation { other = ally,
            kind = FactionRelationKind.Ally, baseGoodwill = 100 } });
        Set(game.World.factionManager, "ofPlayer", player);
        var map = Raw<Map>(); map.info = new MapInfo { Size = new IntVec3(10, 1, 10) };
        game.Maps.Add(map);
        map.mapPawns = new MapPawns(map);
        map.passingShipManager = new PassingShipManager(map);
        map.cellIndices = new CellIndices(map);
        map.terrainGrid = new TerrainGrid(map);
        map.listerThings = new ListerThings(ListerThingsUse.Global);
        map.components = new List<MapComponent>();
        var ownership = new SubstructureOwnership(map); map.components.Add(ownership);
        var owners = new int[100]; owners[22] = 401; owners[23] = 401;
        Set(ownership, "ownerGrid", owners);
        var foundation = Raw<TerrainDef>(); foundation.isFoundation = true;
        map.terrainGrid.foundationGrid[22] = map.terrainGrid.foundationGrid[23] = foundation;
        var def = Raw<ThingDef>(); def.defName = "PublicConsoleFixture"; def.category = ThingCategory.Building;
        def.building = new BuildingProperties(); def.size = IntVec2.One; def.comps = new List<CompProperties>();
        ThingDefOf.PilotConsole = def;
        var building = Raw<Building>(); building.def = def;
        Set(building, "mapIndexOrState", (sbyte)(game.Maps.Count - 1));
        Set(building, "positionInt", new IntVec3(2, 0, 2)); Set(building, "factionInt", ally);
        var console = new CompDeltaVPilotConsole { parent = building, shipId = 401, isMain = true, isPublicFacility = true };
        Set(building, "comps", new List<ThingComp> { console });
        Set(map.listerThings, "listsByDef", new Dictionary<ThingDef, List<Thing>> { [def] = new List<Thing> { building } });
        map.listerThings.AllThings.Add(building);
        var shieldBuilding = Raw<Building>();
        shieldBuilding.def = Raw<ThingDef>();
        shieldBuilding.def.defName = "RangeShieldFixture";
        shieldBuilding.def.category = ThingCategory.Building;
        shieldBuilding.def.size = IntVec2.One;
        shieldBuilding.def.building = new BuildingProperties();
        var shieldProps = new CompProperties_SpaceShield();
        shieldBuilding.def.comps = new List<CompProperties> { shieldProps };
        shieldBuilding.thingIDNumber = 952;
        Set(shieldBuilding, "mapIndexOrState", (sbyte)(game.Maps.Count - 1));
        Set(shieldBuilding, "positionInt", new IntVec3(3, 0, 2));
        Set(shieldBuilding, "comps", new List<ThingComp> {
            new CompSpaceShield { parent = shieldBuilding, props = shieldProps }
        });
        map.listerThings.AllThings.Add(shieldBuilding);
        var universe = game.GetComponent<UniverseManager>();
        var frame = new MapSpaceObject(950, map, default); universe.objects.Add(frame);
        Set(universe, "objectById", null);
        Current.Game.GetComponent<UniverseManager>().ShipStructure.InvalidateAll();
        var ship = console.Vessel;
        Check(PlayerAccess.CanOperate(PlayerAccessLevel.Player) && PlayerAccess.CanOperate(PlayerAccessLevel.Public)
            && !PlayerAccess.CanOperate(PlayerAccessLevel.Neutral) && !PlayerAccess.CanOperate(PlayerAccessLevel.Hostile),
            "shared access policy limits operation to player and public objects");
        Check(PlayerAccess.CanInteract(PlayerAccessLevel.Player) && PlayerAccess.CanInteract(PlayerAccessLevel.Public)
            && PlayerAccess.CanInteract(PlayerAccessLevel.Neutral) && !PlayerAccess.CanInteract(PlayerAccessLevel.Hostile),
            "shared access policy permits interaction with every non-hostile object");
        Check(PlayerAccess.CanHack(PlayerAccessLevel.Neutral, PlayerAccessLevel.Hostile)
            && !PlayerAccess.CanHack(PlayerAccessLevel.Neutral, PlayerAccessLevel.Neutral)
            && !PlayerAccess.CanHack(PlayerAccessLevel.Hostile, PlayerAccessLevel.Hostile),
            "shared access policy reserves hacking for a usable source and hostile target");
        Check(ship.PlayerAccessLevel == PlayerAccessLevel.Public && ship.PlayerMayOperate
            && PublicFacility.PlayerMayUse(building), "allied public ship grants use without changing ownership");
        Check(!universe.PlayerReferenceObjects().Contains(frame), "empty public facility cannot keep itself or nearby maps loaded");
        var visitor = Raw<Pawn>(); Set(visitor, "factionInt", player);
        var door = Raw<Building_HackableDoor>();
        Set(door, "mapIndexOrState", (sbyte)(game.Maps.Count - 1));
        var briefing = new CompTutorialRangeBriefing { parent = building, entranceDoor = door };
        var shieldTerminal = new CompTutorialShieldTerminal { parent = building,
            targetObjectId = frame.objectId, shieldThingId = shieldBuilding.thingIDNumber };
        void CheckRangeTerminals(Pawn pawn, bool allowed, string context)
        {
            foreach (CompUseEffect effect in new CompUseEffect[] { briefing, shieldTerminal })
            {
                var access = effect.CanBeUsedBy(pawn);
                Check(access.Accepted == allowed && (allowed || access.Reason == "DeltaV_Range_NoAccess"),
                    effect.GetType().Name + " " + context);
            }
        }
        CheckRangeTerminals(visitor, true, "allows a player colonist to operate public terminals");
        Set(building, "factionInt", player);
        CheckRangeTerminals(visitor, true, "allows a player colonist to operate their own terminals after ownership changes");
        Set(building, "factionInt", ally);
        var nonPlayerPawn = Raw<Pawn>(); Set(nonPlayerPawn, "factionInt", ally);
        CheckRangeTerminals(nonPlayerPawn, false, "rejects a non-player operator at public terminals");
        var spawned = (List<Pawn>)AccessTools.Field(typeof(MapPawns), "pawnsSpawned").GetValue(map.mapPawns);
        spawned.Add(visitor);
        Check(universe.PlayerReferenceObjects().Contains(frame), "occupied public training ship remains an exploration reference");
        spawned.Clear();
        Check(!universe.PlayerReferenceObjects().Contains(frame), "leaving public facility releases its distance reference");
        sbyte previousMapIndex = game.currentMapIndex;
        try
        {
            game.currentMapIndex = (sbyte)game.Maps.IndexOf(map);
            Check(universe.PlayerReferenceObjects().Contains(frame), "focused public ship supports remote piloting and nearby loading");
        }
        finally { game.currentMapIndex = previousMapIndex; }
        Check(!universe.PlayerReferenceObjects().Contains(frame), "switching away releases empty public facility");
        Check(building.Faction == ally && PublicFacility.ConsoleAt(map, new IntVec3(3, 0, 2)) == console,
            "public rules protect the whole stamped domain");
        Check(!building.ClaimableBy(player), "native claim path rejects public facilities");
        Check(building.DeconstructibleBy(player), "native deconstruction remains available with goodwill cost");
        console.isPublicFacility = false;
        Check(ship.PlayerAccessLevel == PlayerAccessLevel.Neutral && !ship.PlayerMayOperate
            && PublicFacility.ConsoleAt(map, building.Position) == null, "ordinary ally remains neutral without a public grant");
        CheckRangeTerminals(visitor, false, "rejects an allied terminal without public access");
        console.isPublicFacility = true;
        relation.kind = FactionRelationKind.Neutral;
        Check(ship.PlayerAccessLevel == PlayerAccessLevel.Public && ship.PlayerMayOperate
            && PublicFacility.PlayerMayUse(building), "explicit public access remains valid for a non-hostile neutral faction");
        CheckRangeTerminals(visitor, true, "keeps public access when the facility faction is neutral");
        relation.kind = FactionRelationKind.Hostile;
        Check(ship.PlayerAccessLevel == PlayerAccessLevel.Hostile && !ship.PlayerMayOperate
            && !PublicFacility.PlayerMayUse(building), "hostility overrides the public flag and revokes control");
        CheckRangeTerminals(visitor, false, "rejects hostile terminals despite the public flag");
        relation.kind = FactionRelationKind.Ally;
        var placement = AccessTools.Method(typeof(Patch_PublicFacilityConstruction), "Postfix");
        def.size = new IntVec2(2, 1);
        object[] placementArgs = { def, new IntVec3(1, 0, 2), Rot4.North, map, false, (AcceptanceReport)true };
        placement.Invoke(null, placementArgs);
        Check(!((AcceptanceReport)placementArgs[5]).Accepted, "multi-cell blueprint cannot overlap public domain from outside");
        placementArgs[4] = true; placementArgs[5] = (AcceptanceReport)true; placement.Invoke(null, placementArgs);
        Check(((AcceptanceReport)placementArgs[5]).Accepted, "explicit god mode keeps construction override");
        placementArgs[1] = new IntVec3(6, 0, 6); placementArgs[4] = false; placementArgs[5] = (AcceptanceReport)true;
        placement.Invoke(null, placementArgs);
        Check(((AcceptanceReport)placementArgs[5]).Accepted, "unclaimed construction remains available");
        def.size = IntVec2.One;

        var shelf = Raw<Building_Storage>();
        shelf.def = Raw<ThingDef>();
        shelf.def.defName = "PublicShelfFixture";
        shelf.def.size = IntVec2.One;
        shelf.def.category = ThingCategory.Building;
        shelf.def.thingClass = typeof(Building_Storage);
        shelf.def.comps = new List<CompProperties>();
        shelf.def.building = new BuildingProperties { fixedStorageSettings = new StorageSettings() };
        Set(shelf, "mapIndexOrState", (sbyte)(game.Maps.Count - 1));
        Set(shelf, "positionInt", new IntVec3(3, 0, 2)); Set(shelf, "factionInt", ally);
        shelf.settings = new StorageSettings(); shelf.settings.Priority = StoragePriority.Critical;
        shelf.settings.filter = new SteelFilter();
        var steel = Raw<Thing>(); steel.def = CreateSteel(); steel.stackCount = 75;
        steel.def.virtualDefs = new List<ThingDef>();
        Set(steel, "mapIndexOrState", (sbyte)(game.Maps.Count - 1)); Set(steel, "positionInt", shelf.Position);
        shelf.settings.filter.SetAllow(steel.def, true); shelf.slotGroup = new SlotGroup(shelf);
        map.haulDestinationManager = new HaulDestinationManager(map);
        map.haulDestinationManager.AllGroupsListForReading.Add(shelf.slotGroup);
        map.haulDestinationManager.AllHaulDestinationsListForReading.Add(shelf);
        ((SlotGroup[,,])AccessTools.Field(typeof(HaulDestinationManager), "groupGrid").GetValue(map.haulDestinationManager))[3,0,2] = shelf.slotGroup;
        var storeBoundary = AccessTools.Method(typeof(StoreUtility), nameof(StoreUtility.IsGoodStoreCell));
        harmony.Patch(storeBoundary, prefix: new HarmonyMethod(typeof(Program), nameof(FixtureStoreCell)));
        try
        {
            Check(StoreUtility.TryFindBestBetterStoreCellFor(steel, null, map, StoragePriority.Low, player, out var found)
                && found == shelf.Position, "native storage search can select allied public shelf");
            Check(StoreUtility.CurrentStoragePriorityOf(steel, forced: true) == StoragePriority.Critical
                && StoreUtility.IsInValidBestStorage(steel), "public storage stays valid for forced hauling and job completion");
            storageCellUsable = false;
            Check(!StoreUtility.TryFindBestBetterStoreCellFor(steel, null, map, StoragePriority.Low, player, out _),
                "public storage retains native cell viability rejection");
            storageCellUsable = true; console.isPublicFacility = false;
            Check(!StoreUtility.TryFindBestBetterStoreCellFor(steel, null, map, StoragePriority.Low, player, out _),
                "ordinary allied shelf remains outside player storage search");
            console.isPublicFacility = true;
        }
        finally { harmony.Unpatch(storeBoundary, HarmonyPatchType.Prefix, harmony.Id); }
        var actor = Raw<Pawn>(); Set(actor, "factionInt", player);
        var goodwillMethod = AccessTools.Method(typeof(Faction), nameof(Faction.TryAffectGoodwillWith));
        harmony.Patch(goodwillMethod, prefix: new HarmonyMethod(typeof(Program), nameof(CaptureGoodwill)));
        try
        {
            goodwillEvents = goodwillDelta = 0;
            ally.Notify_BuildingRemoved(building, actor);
            Check(goodwillEvents == 1 && goodwillDelta == -10, "native removal notification charges public demolition once");
            ally.Notify_BuildingRemoved(building, null);
            PublicFacility.Penalize(ally, null, building);
            Check(goodwillEvents == 1, "unattributed removal cannot blame the player");
            var cut = new DamageDef(); Set(cut, "externalViolence", true); DamageDefOf.Cut = cut;
            PublicFacility.NotifyCut(building, actor, 4);
            Check(goodwillEvents == 2 && goodwillDelta == -14, "engineering tools reuse native damage goodwill");
            ally.Notify_BuildingTookDamage(building, new DamageInfo(cut, 3, instigator: actor));
            Check(goodwillEvents == 3 && goodwillDelta == -17, "ordinary damage keeps exactly one native penalty");
        }
        finally { harmony.Unpatch(goodwillMethod, HarmonyPatchType.Prefix, harmony.Id); }
        var saved = new ConsoleSave(); saved.console.isPublicFacility = true; saved.console.shipId = 401;
        string xml = Scribe.saver.DebugOutputFor(saved), path = Path.GetTempFileName();
        try
        {
            var document = new XmlDocument(); document.LoadXml(xml);
            File.WriteAllText(path, "<root><run>" + document.DocumentElement.InnerXml + "</run></root>");
            Scribe.loader.InitLoading(path);
            var loaded = new ConsoleSave(); Scribe.EnterNode("run"); loaded.ExposeData(); Scribe.ExitNode();
            Scribe.loader.FinalizeLoading();
            Check(loaded.console.isPublicFacility && loaded.console.shipId == 401, "native console Scribe retains public access and ship identity");
        }
        finally { Scribe.ForceStop(); File.Delete(path); }
        universe.objects.Remove(frame); game.Maps.Remove(map);
        Set(universe, "objectById", null);
        harmony.Unpatch(dlcGate, HarmonyPatchType.Prefix, harmony.Id);
        AccessTools.Field(typeof(DefOfHelper), "bindingNow").SetValue(null, false);
    }

}
