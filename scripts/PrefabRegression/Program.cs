using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using DeltaV;
using RimExodus.Maps;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

// Runs real prefab loading, vanilla turret/Verb serialization and cross-reference resolution.
// Headless cases use Scribe and a small map fixture without rendering.
internal static class Program
{
    static readonly List<string> errors = new List<string>();
    static int checks;
    static readonly Type state = typeof(MapPrefabThingEntry).Assembly.GetType("RimExodus.Maps.MapPrefabThingState");
    static readonly Type exportBackend = typeof(MapPrefab).Assembly.GetType("DeltaV.SharedMapBackend");

    static int Main(string[] args)
    {
        AssemblyLoadContext.Default.Resolving += (_, name) =>
        {
            string path = Path.Combine(args[0], name.Name + ".dll");
            return File.Exists(path) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(path) : null;
        };
        try
        {
            args = RegressionCaseRunner.DriverArguments(args);
            if (args.Length == 2)
                RegressionCaseRunner.Run("Prefab", new() {
                    ["state-roundtrip"] = () => NativeCase(CheckTurretRoundTrip),
                    ["ship-orders"] = () => NativeCase(() => CheckShipOrders(args[1])),
                    ["crew-markers"] = () => NativeCase(() => CheckCrewMarkers(args[1])),
                    ["crew-door-keep"] = () => NativeCase(() => CheckDoorStack(args[1], false)),
                    ["crew-door-expand"] = () => NativeCase(() => CheckDoorStack(args[1], true)),
                    ["stable-ids"] = StablePrefabUuids,
                    ["missing-defs"] = () => NativeCase(ImportMissingDefs),
                    ["plant-growers"] = () => NativeCase(PlantGrowerContents)
                });
            else RunContent(args.Skip(2).ToArray());

            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally { Scribe.ForceStop(); }
    }

    static void Check(bool value, string name)
    {
        if (!value) throw new Exception("FAIL " + name);
        checks++;
        Console.WriteLine("PASS " + name);
    }
    static bool DisableVerboseLogging(ref bool __result) { __result = false; return false; }
    static bool DisablePlantRenderingInitializer() { return false; }
    static bool CaptureError(string text) { errors.Add(text); Console.WriteLine(text); return false; }
    static void NoErrors(string phase) => Check(errors.Count == 0, phase + ": " + string.Join("\n", errors));
    static object Call(string method, params object[] args) => state.GetMethod(method,
        BindingFlags.Static | BindingFlags.Public).Invoke(null, args);
    static List<Thing> Instantiate(List<MapPrefabThingEntry> entries) =>
        MapPrefabThingState.Instantiate(entries, "regression", null, true);

    static void RunContent(string[] args)
    {
        bool requireEnvironment = false, requireRoofCoverage = false;
        float? temperature = null, vacuum = null;
        var paths = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--require-environment": requireEnvironment = true; break;
                case "--require-roof-coverage": requireRoofCoverage = true; break;
                case "--expected-temperature": temperature = float.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--expected-vacuum": vacuum = float.Parse(args[++i], CultureInfo.InvariantCulture); break;
                default:
                    if (Directory.Exists(args[i]))
                        paths.AddRange(Directory.GetFiles(args[i], "*.xml", SearchOption.AllDirectories));
                    else paths.Add(args[i]);
                    break;
            }
        }
        if (paths.Count == 0) throw new ArgumentException("Specify at least one prefab XML file or a directory containing prefab XML.");
        var requirements = new PrefabEnvironmentRequirements(requireEnvironment, requireRoofCoverage, temperature, vacuum);
        var cases = new Dictionary<string, Action>();
        foreach (string path in paths.Select(Path.GetFullPath).Distinct().OrderBy(p => p, StringComparer.Ordinal))
        {
            string name = $"{cases.Count + 1}-{Path.GetFileNameWithoutExtension(path)}";
            cases.Add(name, () => NativeCase(() => {
                var xml = new System.Xml.XmlDocument();
                xml.Load(path);
                PrefabContentValidation.Validate(xml, path, requirements, errors, Check);
            }));
        }
        RegressionCaseRunner.Run("PrefabContent", cases);
    }

    static void NativeCase(Action check)
    {
        using var logLock = Log.LockMessages();
        PrepareNativeFixture();
        check();
        NoErrors("native fixture");
    }

    static void PrepareNativeFixture()
    {
        // Redirect native log presentation; Scribe/identity logic remains unpatched.
        var harmony = new Harmony("DeltaV.PrefabRegression");
        foreach (string method in new[] { "Error", "Warning" })
            harmony.Patch(AccessTools.Method(typeof(Log), method, new[] { typeof(string) }),
                prefix: new HarmonyMethod(typeof(Program), nameof(CaptureError)));
        harmony.Patch(AccessTools.PropertyGetter(typeof(Prefs), nameof(Prefs.LogVerbose)),
            prefix: new HarmonyMethod(typeof(Program), nameof(DisableVerboseLogging)));
        harmony.Patch(typeof(Plant).TypeInitializer,
            prefix: new HarmonyMethod(typeof(Program), nameof(DisablePlantRenderingInitializer)));
        DeepProfiler.enabled = false;
        var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        game.uniqueIDsManager = new UniqueIDsManager();
        var world = (World)RuntimeHelpers.GetUninitializedObject(typeof(World));
        world.factionManager = new FactionManager();
        AccessTools.Field(typeof(Game), "worldInt").SetValue(game, world);
        Current.Game = game;
        var pack = (ModContentPack)RuntimeHelpers.GetUninitializedObject(typeof(ModContentPack));
        pack.assemblies = new ModAssemblyHandler(pack);
        pack.assemblies.loadedAssemblies.Add(typeof(CompShipCombatAI).Assembly);
        pack.assemblies.loadedAssemblies.Add(typeof(PrefabRegressionPassenger).Assembly);
        LoadedModManager.RunningModsListForReading.Add(pack);
    }

    static void ImportMissingDefs()
    {
        ThingDef NewDef(string name)
        {
            var def = (ThingDef)RuntimeHelpers.GetUninitializedObject(typeof(ThingDef));
            def.defName = name;
            def.category = ThingCategory.Item;
            def.thingClass = typeof(ThingWithComps);
            def.stackLimit = 1;
            def.virtualDefs = new List<ThingDef>();
            DefDatabase<ThingDef>.Add(def);
            return def;
        }

        var category = new StuffCategoryDef { defName = "PrefabFixtureMaterialCategory" };
        ThingDef validStuff = NewDef("PrefabFixtureMaterial");
        validStuff.stuffProps = new StuffProperties { categories = new List<StuffCategoryDef> { category } };
        ThingDef otherStuff = NewDef("PrefabFixtureOtherMaterial");
        otherStuff.stuffProps = new StuffProperties { categories = new List<StuffCategoryDef>() };
        ThingDef validItem = NewDef("PrefabFixtureAllowed");
        var special = new SpecialThingFilterDef { defName = "PrefabFixtureSpecial" };
        DefDatabase<SpecialThingFilterDef>.Add(special);

        ThingDef holder = NewDef("PrefabFixtureFilterHolder");
        holder.stuffCategories = new List<StuffCategoryDef> { category };
        holder.defaultStuff = validStuff;
        holder.comps = new List<CompProperties> { new CompProperties(typeof(CompPrefabRegressionFilter)) };

        MapPrefabThingEntry Entry(int offset)
        {
            var thing = new ThingWithComps { def = holder, thingIDNumber = 2100240 + offset };
            thing.SetStuffDirect(validStuff);
            thing.InitializeComps();
            var filter = thing.GetComp<CompPrefabRegressionFilter>().filter;
            filter.SetAllow(validItem, true);
            filter.SetAllow(special, false);
            return new MapPrefabThingEntry { def = holder, stuff = validStuff, pos = new IntVec3(offset, 0, 0),
                stateXml = (string)Call("Capture", thing) };
        }
        const string missingThing = "PrefabFixtureMissingThing", missingStuff = "PrefabFixtureMissingStuff";
        const string missingAllowed = "PrefabFixtureMissingAllowed", missingSpecial = "PrefabFixtureMissingSpecial";
        var source = new MapPrefabDocument { name = "missing-def regression", size = new IntVec2(4, 4) };
        source.thingEntries.Add(Entry(1));
        source.thingEntries.Add(Entry(2));
        string intact = source.ToXml();
        string WithMissingFilters(string filterState, string name, string missing, bool keepOriginal)
        {
            string element = $"<li>{name}</li>";
            return filterState.Replace(element, (keepOriginal ? element : "") + $"<li>{missing}</li>");
        }
        var first = source.thingEntries[0];
        first.stateXml = WithMissingFilters(first.stateXml, validItem.defName, missingAllowed, true);
        first.stateXml = WithMissingFilters(first.stateXml, special.defName, missingSpecial, true);
        var second = source.thingEntries[1];
        second.stateXml = WithMissingFilters(second.stateXml, validItem.defName, missingAllowed, false);
        second.stateXml = WithMissingFilters(second.stateXml, special.defName, missingSpecial, false);
        var deleted = (ThingDef)RuntimeHelpers.GetUninitializedObject(typeof(ThingDef));
        deleted.defName = missingThing;
        source.thingEntries.Insert(1, new MapPrefabThingEntry { def = deleted, pos = IntVec3.Zero });
        string missing = source.ToXml().Replace(">" + validStuff.defName + "<", ">" + missingStuff + "<");
        string fixturePath = Path.Combine(RegressionCaseRunner.DirectoryForCase, "missing-def-prefab.xml");

        MapPrefabDocument Read(string xml, PrefabImportOptions options)
        {
            File.WriteAllText(fixturePath, xml);
            return MapPrefabDocument.Load(fixturePath, options);
        }

        var decoder = state.GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .Single(method => method.Name == "Instantiate");
        var importChanges = typeof(MapPrefabDocument).GetField("ImportChanges", BindingFlags.Instance | BindingFlags.NonPublic);
        List<ThingWithComps> Decode(MapPrefabDocument doc)
            => ((List<Thing>)decoder.Invoke(null, new[] { (object)doc.thingEntries, doc.name, null, true, false,
                true, importChanges.GetValue(doc), null })).Cast<ThingWithComps>().ToList();

        bool strictRejected = false;
        try { Read(missing, null); }
        catch (InvalidDataException) { strictRejected = true; }
        Check(strictRejected, "strict load rejects missing stuff");
        strictRejected = false;
        try { Read(missing.Replace(missingStuff, validStuff.defName), null); }
        catch (InvalidDataException ex) when (ex.Message.Contains(missingThing)) { strictRejected = true; }
        Check(strictRejected, "strict load rejects missing ThingDef");

        var options = new PrefabImportOptions
        {
            SkipMissingThings = true, SkipMissingFilterDefs = true, MissingStuff = MissingPrefabDef.Replace,
            DefaultStuff = validStuff,
        };
        var resolved = Read(missing, options);
        Check(resolved.thingEntries.Select(entry => entry.pos.x).SequenceEqual(new[] { 1, 2 }),
            "surviving Thing states retain their order and coordinates");
        Check(resolved.thingEntries.All(entry => entry.stuff == validStuff && entry.stateXml.Contains($"<stuff>{validStuff.defName}</stuff>")),
            "replacement stuff updates placement and Scribe state");
        var decoded = Decode(resolved);
        Check(decoded.All(thing => thing.Stuff == validStuff), "native Scribe reads replacement stuff");
        var keptFilter = decoded[0].GetComp<CompPrefabRegressionFilter>().filter;
        var emptyFilter = decoded[1].GetComp<CompPrefabRegressionFilter>().filter;
        Check(keptFilter.Allows(validItem) && !keptFilter.Allows(special),
            "native Scribe keeps the working Def and special filter settings");
        Check(emptyFilter.AllowedDefCount == 0 && !emptyFilter.IsAlwaysDisallowedDueToSpecialFilters(validItem),
            "fully pruned lists are usable empty native lists");
        Check(resolved.thingEntries[0].stateXml.Contains(missingSpecial),
            "Scribe filter sanitation operates on a per-import copy");

        options.DefaultStuff = otherStuff;
        Check(Read(missing, options).ThingCellCount == 0, "incompatible configured stuff skips the affected entities");
        options.UseVanillaDefaultStuff = true;
        var vanillaDefaulted = Decode(Read(missing, options));
        Check(vanillaDefaulted.Count == 2 && vanillaDefaulted.All(thing => thing.Stuff == validStuff),
            "vanilla default stuff is tried if explicitly enabled");
        options.MissingStuff = MissingPrefabDef.Skip;
        Check(Read(missing, options).ThingCellCount == 0, "skip policy is independent of the configured default stuff");
        var allAvailable = Decode(Read(intact, options));
        Check(allAvailable.Count == 2 && allAvailable.All(thing => thing.Stuff == validStuff
            && thing.GetComp<CompPrefabRegressionFilter>().filter.Allows(validItem)
            && !thing.GetComp<CompPrefabRegressionFilter>().filter.Allows(special)),
            "available Defs and materials survive with the tolerant policy enabled");
        holder.defaultStuff = null;
        holder.stuffCategories = new List<StuffCategoryDef> { new StuffCategoryDef { defName = "PrefabFixtureUnavailableCategory" } };
        options.MissingStuff = MissingPrefabDef.Replace;
        Check(Read(missing, options).ThingCellCount == 0, "no compatible installed material safely skips the affected entities");
        NoErrors("missing Def import");
    }

    static void PlantGrowerContents()
    {
        ThingDef NewDef(string name, ThingCategory category, Type thingClass, bool useHitPoints)
        {
            var def = (ThingDef)RuntimeHelpers.GetUninitializedObject(typeof(ThingDef));
            def.defName = name;
            def.category = category;
            def.thingClass = thingClass;
            def.stackLimit = 1;
            def.size = IntVec2.One;
            def.useHitPoints = useHitPoints;
            def.comps = new List<CompProperties>();
            def.virtualDefs = new List<ThingDef>();
            DefDatabase<ThingDef>.Add(def);
            return def;
        }

        ThingDef plantDef = NewDef("PrefabRegressionPlant", ThingCategory.Plant, typeof(Plant), true);
        plantDef.plant = new PlantProperties { neverBlightable = false };
        ThingDef growerDef = NewDef("PrefabRegressionGrower", ThingCategory.Building,
            typeof(Building_PlantGrower), true);
        growerDef.building = new BuildingProperties { defaultPlantToGrow = plantDef };
        ThingDef blightDef = NewDef("PrefabRegressionBlight", ThingCategory.Ethereal, typeof(Blight), false);
        ThingDef itemDef = NewDef("PrefabRegressionItem", ThingCategory.Item, typeof(ThingWithComps), false);

        var grower = new Building_PlantGrower
        {
            def = growerDef, thingIDNumber = 2100250, Position = new IntVec3(4, 0, 4), HitPoints = 86,
        };
        grower.SetPlantDefToGrow(plantDef);
        var plant = new Plant
        {
            def = plantDef, thingIDNumber = 2100251, Position = new IntVec3(4, 0, 4),
            Growth = 0.63f, Age = 23456, sown = true, HitPoints = 37,
        };
        AccessTools.Field(typeof(Plant), "unlitTicks").SetValue(plant, 3456);
        AccessTools.Field(typeof(Plant), "madeLeaflessTick").SetValue(plant, 4567);
        var blight = new Blight
        {
            def = blightDef, thingIDNumber = 2100252, Position = new IntVec3(4, 0, 4), Severity = 0.58f,
        };
        AccessTools.Field(typeof(Blight), "lastPlantHarmTick").SetValue(blight, 5678);
        var wildPlant = new Plant
        {
            def = plantDef, thingIDNumber = 2100253, Position = new IntVec3(7, 0, 7), Growth = 0.31f,
        };
        var strayBlight = new Blight
        {
            def = blightDef, thingIDNumber = 2100254, Position = new IntVec3(7, 0, 7), Severity = 0.42f,
        };
        var item = new ThingWithComps
        {
            def = itemDef, thingIDNumber = 2100255, Position = new IntVec3(5, 0, 4),
        };

        MethodInfo include = exportBackend.GetMethod("ShouldExportThing", BindingFlags.Static | BindingFlags.NonPublic);
        MethodInfo order = exportBackend.GetMethod("OrderExportThings", BindingFlags.Static | BindingFlags.NonPublic);
        var plants = new HashSet<Thing> { plant };
        var blights = new HashSet<Thing> { blight };
        bool Included(Thing thing) => (bool)include.Invoke(null, new object[] { thing, plants, blights });
        Check(Included(grower) && Included(item) && Included(plant) && Included(blight),
            "export policy includes buildings, items and selected grower dependants");
        Check(!Included(wildPlant) && !Included(strayBlight),
            "export policy excludes unrelated plants and blight");
        var ordered = ((IEnumerable<Thing>)order.Invoke(null,
            new object[] { new Thing[] { blight, plant, grower } })).ToList();
        Check(ordered.SequenceEqual(new Thing[] { grower, plant, blight }),
            "export order places grower before plant before blight");

        MapPrefabThingEntry Entry(Thing thing) => new MapPrefabThingEntry
        {
            def = thing.def,
            pos = thing.Position,
            stateXml = (string)Call("Capture", thing),
        };
        var entries = new List<MapPrefabThingEntry> { Entry(grower), Entry(plant), Entry(blight) };
        string plantState = entries[1].stateXml;
        Check(plantState.Contains("<growth>"), "plant Scribe state contains growth");
        Check(plantState.Contains("<age>23456</age>"), "plant Scribe state contains age");
        Check(plantState.Contains("<unlitTicks>3456</unlitTicks>"), "plant Scribe state contains light timer");
        Check(plantState.Contains("<madeLeaflessTick>4567</madeLeaflessTick>"),
            "plant Scribe state contains leafless timer");
        Check(plantState.Contains("<sown>True</sown>"), "plant Scribe state contains sown flag");
        Check(plantState.Contains("<health>37</health>"), "plant Scribe state contains health");

        var first = Instantiate(entries);
        var second = Instantiate(entries);
        NoErrors("plant grower capture and instantiate twice");
        void CheckCopy(List<Thing> copy, string label)
        {
            var copiedGrower = (Building_PlantGrower)copy[0];
            var copiedPlant = (Plant)copy[1];
            var copiedBlight = (Blight)copy[2];
            Check(copiedGrower.GetPlantDefToGrow() == plantDef && copiedGrower.HitPoints == 86,
                label + " restores grower selection and health");
            Check(Math.Abs(copiedPlant.Growth - 0.63f) < 0.0001f && copiedPlant.Age == 23456
                && copiedPlant.sown && copiedPlant.HitPoints == 37
                && (int)AccessTools.Field(typeof(Plant), "unlitTicks").GetValue(copiedPlant) == 3456
                && (int)AccessTools.Field(typeof(Plant), "madeLeaflessTick").GetValue(copiedPlant) == 4567,
                label + " restores all plant growth state");
            Check(Math.Abs(copiedBlight.Severity - 0.58f) < 0.0001f
                && (int)AccessTools.Field(typeof(Blight), "lastPlantHarmTick").GetValue(copiedBlight) == 5678,
                label + " restores blight state");
        }
        CheckCopy(first, "first clone");
        CheckCopy(second, "second clone");
        Check(new Thing[] { grower, plant, blight }.Concat(first).Concat(second)
                .Select(thing => thing.GetUniqueLoadID()).Distinct().Count() == 9,
            "source and plant grower clones have independent Thing IDs");
    }

    static void StablePrefabUuids()
    {
        Check(AccessTools.Field(typeof(Building_SpaceTradeTerminal), "terminalUuid") == null
            && AccessTools.Field(typeof(CompPrefabMarker), "markerUuid") == null,
            "prefab terminals and markers require no per-instance UUID identity");
        Check(AccessTools.Method(typeof(Building_SpaceTradeTerminal), "ValidatePrefabEndpoints") == null
            && AccessTools.Method(typeof(CompPrefabMarker), "ValidatePrefabMarkerUuids") == null,
            "prefab loading contains no UUID validation gate");
    }

    static void CheckTurretRoundTrip()
    {
        // Def constructors preload shaders; only those rendering defaults are bypassed here.
        var gunDef = (ThingDef)RuntimeHelpers.GetUninitializedObject(typeof(ThingDef));
        gunDef.defName = "PrefabRegressionGun";
        gunDef.category = ThingCategory.Item;
        gunDef.thingClass = typeof(ThingWithComps);
        gunDef.stackLimit = 1;
        gunDef.comps = new List<CompProperties> { new CompProperties(typeof(CompEquippable)) };
        AccessTools.Field(typeof(ThingDef), "verbs").SetValue(gunDef,
            new List<VerbProperties> { new VerbProperties { verbClass = typeof(Verb_Shoot) } });
        var turretDef = (ThingDef)RuntimeHelpers.GetUninitializedObject(typeof(ThingDef));
        turretDef.defName = "PrefabRegressionTurret";
        turretDef.category = ThingCategory.Building;
        turretDef.thingClass = typeof(Building_TurretGun);
        turretDef.stackLimit = 1;
        turretDef.building = new BuildingProperties { turretGunDef = gunDef };
        turretDef.comps = new List<CompProperties> { new CompProperties(typeof(CompPrefabRegressionReference)) };
        DefDatabase<ThingDef>.Add(gunDef);
        DefDatabase<ThingDef>.Add(turretDef);
        var gun = new ThingWithComps { def = gunDef, thingIDNumber = 2100221 };
        gun.InitializeComps();
        var turret = new Building_TurretGun { def = turretDef, thingIDNumber = 2100220, gun = gun };
        turret.InitializeComps();
        var links = turret.GetComp<CompPrefabRegressionReference>();
        links.target = gun;
        links.verb = gun.GetComp<CompEquippable>().PrimaryVerb;
        AccessTools.Field(typeof(Verb), "lastShotTick").SetValue(links.verb, 123);
        gun.questTags = new List<string> { "source-only" };
        var entries = new List<MapPrefabThingEntry> {
            new MapPrefabThingEntry { def = turretDef, stateXml = (string)Call("Capture", turret) }
        };
        File.WriteAllText(Path.Combine(RegressionCaseRunner.DirectoryForCase, "prefab-source.xml"), entries[0].stateXml);
        var first = (Building_TurretGun)Instantiate(entries).Single();
        var second = (Building_TurretGun)Instantiate(entries).Single();
        NoErrors("capture and instantiate twice");
        Check(first != null && second != null && first.gun != null && second.gun != null, "both turret graphs restored");
        var identities = new[] { turret, gun, first, first.gun, second, second.gun }
            .Select(t => t.GetUniqueLoadID()).ToList();
        Check(identities.Distinct().Count() == identities.Count, "source and both clones have distinct root and nested Thing IDs");
        foreach (var copy in new[] { first, second })
        {
            var refs = copy.GetComp<CompPrefabRegressionReference>();
            var verb = copy.GunCompEq.PrimaryVerb;
            Check(ReferenceEquals(refs.target, copy.gun) && ReferenceEquals(refs.verb, verb), "internal Thing/Verb references point to the same cloned objects");
            Check(verb.caster == copy && verb.LastShotTick == 123, "turret caster binding and saved Verb state preserved");
            Check(verb.loadID == Verb.CalculateUniqueLoadID(copy.GunCompEq, 0), "Verb identity follows the new gun identity");
            Check(copy.gun.questTags == null, "nested Thing source quest tags cleared");
        }
        Check(first.GunCompEq.PrimaryVerb.GetUniqueLoadID() != second.GunCompEq.PrimaryVerb.GetUniqueLoadID(), "cloned Verb IDs differ");

        // Save the source and two prefab clones together; then use ordinary Scribe, no prefab remap.
        string path = Path.Combine(RegressionCaseRunner.DirectoryForCase, "prefab-roundtrip.xml");
        var saved = new List<Thing> { turret, first, second };
        Scribe.saver.InitSaving(path, "fixture");
        Scribe_Collections.Look(ref saved, "things", LookMode.Deep);
        Scribe.saver.FinalizeSaving();
        List<Thing> restored = null;
        Scribe.loader.InitLoading(path);
        Scribe_Collections.Look(ref restored, "things", LookMode.Deep);
        var loadedObjects = Scribe.loader.crossRefs.crossReferencingExposables.ToArray();
        var loadIDs = loadedObjects.OfType<ILoadReferenceable>().Select(t => t.GetUniqueLoadID()).ToList();
        Check(loadIDs.Count == loadIDs.Distinct().Count(), "ordinary reload registry contains no duplicate load IDs");
        Scribe.loader.FinalizeLoading();
        NoErrors("ordinary save/reload");
        Check(restored.Count == 3, "ordinary reload preserves all three turrets");
        foreach (Building_TurretGun copy in restored)
            Check(ReferenceEquals(copy.GetComp<CompPrefabRegressionReference>().target, copy.gun)
                && ReferenceEquals(copy.GetComp<CompPrefabRegressionReference>().verb, copy.GunCompEq.PrimaryVerb)
                && copy.GunCompEq.PrimaryVerb.LastShotTick == 123, "ordinary reload preserves each turret's own graph and Verb state");
    }

    static void CheckDoorStack(string gameRoot, bool expand)
    {
        VanillaGameFixture.LoadStorageDefs(gameRoot, Check);
        var core = Path.Combine(gameRoot, "Data", "Core", "Defs", "ThingDefs_Buildings");
        var markerPath = Path.Combine(AppContext.BaseDirectory, "../../../../1.6/Defs/ThingDefs_Buildings/MapPrefabMarkers.xml");
        ThingDef ReadBuilding(string path, string name)
        {
            var xml = new System.Xml.XmlDocument();
            xml.Load(path);
            var node = xml.SelectSingleNode($"/Defs/ThingDef[defName='{name}']");
            // Only placement properties are needed. Follow the file-local Door -> DoorBase inheritance.
            string Value(string key)
            {
                for (var current = node; current != null; current = xml.SelectSingleNode(
                    $"/Defs/ThingDef[@Name='{current.Attributes["ParentName"]?.Value}']"))
                    if (current.SelectSingleNode(key) is { } value) return value.InnerText;
                return null;
            }
            var def = new ThingDef { defName = name, category = ThingCategory.Building,
                thingClass = GenTypes.GetTypeInAnyAssembly(Value("thingClass")), building = new BuildingProperties() };
            if (Value("building/isEdifice") is string edifice) def.building.isEdifice = bool.Parse(edifice);
            if (Value("building/isPowerConduit") is string conduit) def.building.isPowerConduit = bool.Parse(conduit);
            if (Value("passability") is string passability) def.passability = Enum.Parse<Traversability>(passability);
            foreach (System.Xml.XmlNode comp in node.SelectNodes("comps/li[@Class='CompProperties_Power' or @Class='DeltaV.CompProperties_PrefabPawnSpawner']"))
                def.comps.Add(DirectXmlToObject.ObjectFromXml<CompProperties>(comp, false));
            DefDatabase<ThingDef>.Add(def);
            return def;
        }
        var door = ReadBuilding(Path.Combine(core, "Buildings_Structure.xml"), "Door");
        var wire = ReadBuilding(Path.Combine(core, "Buildings_Power.xml"), "PowerConduit");
        var marker = ReadBuilding(markerPath, "DeltaV_PrefabPawnMarker");
        var kind = new PawnKindDef { defName = "Colonist", race = new ThingDef {
            defName = "DoorStackPawn", category = ThingCategory.Pawn, thingClass = typeof(Pawn), race = new RaceProperties() } };
        DefDatabase<PawnKindDef>.Add(kind);
        DirectXmlCrossRefLoader.ResolveAllWantedCrossReferences(FailMode.LogErrors);
        DirectXmlCrossRefLoader.Clear();
        var binding = AccessTools.Field(typeof(DefOfHelper), "bindingNow");
        binding.SetValue(null, true);
        try { AccessTools.Method(typeof(DefOfHelper), "BindDefsFor").Invoke(null, new object[]{typeof(ThingDefOf)}); }
        finally { binding.SetValue(null, false); }
        Check(GenConstruct.CanPlaceBlueprintOver(marker, door) && GenConstruct.CanPlaceBlueprintOver(door, marker)
            && GenConstruct.CanPlaceBlueprintOver(marker, wire) && GenConstruct.CanPlaceBlueprintOver(wire, marker),
            "marker uses native overlay rules with a door and conduit in both directions");

        var scene = new Harmony("DeltaV.Offline.PrefabDoor");
        void Stub(MethodInfo method, string prefix) => scene.Patch(method, prefix: new HarmonyMethod(typeof(Program), prefix));
        // Retain REF placement, GenSpawn wiping, the ThingGrid and the complete marker Expand path.
        // Replace the Unity world services that a headless map cannot initialize.
        Stub(AccessTools.Method(typeof(Building), "SpawnSetup"), nameof(RegisterStackThing));
        Stub(AccessTools.Method(typeof(Building_Door), "SpawnSetup"), nameof(RegisterStackThing));
        Stub(AccessTools.Method(typeof(Pawn), "SpawnSetup"), nameof(RegisterStackThing));
        Stub(AccessTools.Method(typeof(Building), "Destroy"), nameof(RemoveStackThing));
        Stub(AccessTools.Method(typeof(PawnGenerator), "GeneratePawn", new[]{typeof(PawnGenerationRequest)}), nameof(GenerateStackPawn));
        Stub(AccessTools.Method(typeof(GenGrid), "Walkable", new[]{typeof(IntVec3), typeof(Map)}), nameof(WalkableTestFloor));
        Stub(AccessTools.Method(exportBackend.Assembly.GetType("DeltaV.MapContentSpawner"), "RelinkGravshipComponents"), nameof(SkipStackRelink));
        AccessTools.Field(typeof(Game), "maps").SetValue(Current.Game, new List<Map>());
        Current.Game.components = new List<GameComponent>();
        Current.Game.tickManager = (TickManager)RuntimeHelpers.GetUninitializedObject(typeof(TickManager));
        try
        {
            foreach (bool occupied in expand ? new[]{false, true} : new[]{false})
            {
                var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
                map.info = new MapInfo { Size = new IntVec3(9, 1, 9) };
                map.cellIndices = new CellIndices(map);
                map.thingGrid = new ThingGrid(map);
                map.regionAndRoomUpdater = new RegionAndRoomUpdater(map);
                Find.Maps.Add(map);
                var cell = new IntVec3(4, 0, 4);
                Pawn occupant = occupied ? (Pawn)GenSpawn.Spawn(new Pawn { def = kind.race }, cell, map) : null;
                var doc = new MapPrefabDocument { name = "door stack", size = IntVec2.One };
                foreach (var def in occupied ? new[]{marker, wire, door} : new[]{door, wire, marker})
                {
                    var thing = (Building)Activator.CreateInstance(def.thingClass);
                    thing.def = def;
                    thing.thingIDNumber = 900 + doc.thingEntries.Count;
                    thing.InitializeComps();
                    doc.thingEntries.Add(new MapPrefabThingEntry { def = def, stateXml = MapPrefabThingState.Capture(thing) });
                }
                var result = (PrefabPlacementResult)AccessTools.Method(exportBackend, "Place").Invoke(null,
                    new object[]{doc, map, cell, null, 0, Rot4.North, null, false, expand});
                Check(result.Success, "prefab placement succeeded " + string.Join("\n", result.Errors));
                var stack = cell.GetThingList(map);
                Check(new[]{door, wire}.All(d => stack.Count(t => t.def == d && t.Spawned) == 1),
                    "the original door and conduit both survive on the authored cell");
                var pawns = map.AllCells.SelectMany(c => c.GetThingList(map)).OfType<Pawn>().ToList();
                Check(expand ? result.Things.Count == 2 && stack.All(t => t.def != marker)
                    && pawns.Count == (occupied ? 2 : 1) : stack.Count(t => t.def == marker && t.Spawned) == 1
                    && result.Things.Count == 3 && pawns.Count == 0, "mode keeps or consumes precisely one marker");
                if (expand)
                {
                    var crew = pawns.Single(p => p != occupant);
                    Check(occupied ? occupant.Position == cell && crew.Position != cell && crew.Position.InHorDistOf(cell, 3f)
                        : crew.Position == cell, "only the generated pawn falls back when the doorway is occupied");
                }
            }
        }
        finally { scene.UnpatchAll(scene.Id); }
    }

    static bool RegisterStackThing(Thing __instance, Map map)
    {
        AccessTools.Field(typeof(Thing), "mapIndexOrState").SetValue(__instance, (sbyte)Find.Maps.IndexOf(map));
        map.thingGrid.Register(__instance);
        return false;
    }
    static bool RemoveStackThing(Building __instance)
    {
        __instance.Map.thingGrid.Deregister(__instance);
        AccessTools.Field(typeof(Thing), "mapIndexOrState").SetValue(__instance, (sbyte)-2);
        return false;
    }
    static bool GenerateStackPawn(PawnGenerationRequest __0, ref Pawn __result)
    {
        var map = Find.Maps.Last();
        var door = map.AllCells.SelectMany(c => c.GetThingList(map)).OfType<Building_Door>().Single();
        var stack = door.Position.GetThingList(map);
        Check(stack.Any(t => t.def.building?.isPowerConduit == true)
            && stack.Any(t => t.Spawned && t.TryGetComp<CompPrefabPawnSpawner>() != null),
            "the live marker shares the doorway with the conduit before expansion consumes it");
        __result = new Pawn { def = __0.KindDef.race, kindDef = __0.KindDef };
        return false;
    }
    static bool WalkableTestFloor(ref bool __result) { __result = true; return false; }
    static bool SkipStackRelink() => false;

    static void CheckCrewMarkers(string gameRoot)
    {
        VanillaGameFixture.LoadStorageDefs(gameRoot, Check);
        var race = new ThingDef { defName = "TestBoarder", category = ThingCategory.Pawn,
            thingClass = typeof(PrefabRegressionPassenger), comps = new() { new CompProperties_PawnFleetCommand() } };
        var kind = new PawnKindDef { defName = "TestLancer", race = race };
        var defaultKind = new PawnKindDef { defName = "TestCrew", race = race };
        var side = new Faction { def = new FactionDef { defName = "TestRelayFaction", basicMemberKind = defaultKind } };
        var player = new Faction { def = new FactionDef { defName = "TestRelayPlayer", isPlayer = true } };
        Find.FactionManager.AllFactionsListForReading.AddRange(new[] {side, player});
        AccessTools.Field(typeof(FactionManager), "ofPlayer").SetValue(Find.FactionManager, player);
        DefDatabase<FactionDef>.Add(side.def);
        var weapon = new ThingDef { defName = "TestChargeWeapon", thingClass = typeof(ThingWithComps) };
        var def = new ThingDef { defName = "TestBoardingMarker", category = ThingCategory.Building,
            thingClass = typeof(ThingWithComps), comps = new() { new CompProperties_PrefabPawnSpawner() } };
        DefDatabase<ThingDef>.Add(race); DefDatabase<ThingDef>.Add(weapon); DefDatabase<ThingDef>.Add(def);
        DefDatabase<PawnKindDef>.Add(kind); DefDatabase<PawnKindDef>.Add(defaultKind);
        var markerType = typeof(CompPrefabPawnSpawner);
        var fleetType = exportBackend.GetNestedType("PrefabFleet", BindingFlags.NonPublic);
        var instantiate = state.GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .Single(m => m.Name == "Instantiate" && m.GetParameters().Last().ParameterType == typeof(Action<int, Thing>));
        CompPrefabPawnSpawner Marker(int id)
        {
            var obj = new ThingWithComps { def = def, thingIDNumber = id };
            obj.InitializeComps();
            return obj.GetComp<CompPrefabPawnSpawner>();
        }
        Pawn PawnAt(int id)
        {
            var pawn = new PrefabRegressionPassenger { def = race, kindDef = kind, thingIDNumber = id };
            pawn.InitializeComps();
            return pawn;
        }
        FieldInfo Field(string name) => AccessTools.Field(markerType, name);
        var lead = Marker(2100320);
        var left = Marker(2100321);
        var right = Marker(2100322);
        Check(AccessTools.Method(markerType, "ResolveFaction").Invoke(lead,new object[]{side}) == side
            && AccessTools.Method(markerType, "ResolveKind").Invoke(lead,new object[]{side}) == defaultKind
            && Field("weaponDef").GetValue(lead) == null && !(bool)Field("unarmed").GetValue(lead),
            "blank marker inherits the host faction, basic member and ordinary weapon policy");
        var source = PawnAt(2100329);
        AccessTools.Method(markerType, "CopyPawn").Invoke(lead, new object[] { source });
        source.SetFactionDirect(player);
        AccessTools.Method(markerType, "CopyPawn").Invoke(left, new object[] {source});
        source.SetFactionDirect(side);
        AccessTools.Method(markerType, "CopyPawn").Invoke(right, new object[] {source});
        Field("promote").SetValue(lead, true);
        Field("weaponDef").SetValue(left, weapon);
        Field("unarmed").SetValue(left, false);
        Field("follow").SetValue(left, true);
        Field("leaderThingId").SetValue(left, lead.parent.thingIDNumber);
        Field("leaderThingId").SetValue(right, lead.parent.thingIDNumber);
        var order = new List<int> { 98765, right.parent.thingIDNumber, left.parent.thingIDNumber };
        Field("childThingIds").SetValue(lead, order);
        MapPrefabDocument Export(IEnumerable<CompPrefabPawnSpawner> markers)
        {
            var doc = new MapPrefabDocument();
            foreach (var marker in markers) doc.thingEntries.Add(new MapPrefabThingEntry {
                def = def, stateXml = MapPrefabThingState.Capture(marker.parent) });
            AccessTools.Method(exportBackend, "TrimCrewLinks").Invoke(null, new object[] { doc });
            return doc;
        }
        var original = Export(new[] { lead, left, right });
        Check(!original.thingEntries[0].stateXml.Contains("98765") && order.Count == 3,
            "partial export omits the external sibling without changing live marker data");
        var identities = new HashSet<int>();
        List<CompPrefabPawnSpawner> Rebuild(MapPrefabDocument doc, bool expand)
        {
            var fleet = Activator.CreateInstance(fleetType, true);
            var capture = AccessTools.Method(fleetType, "Capture").CreateDelegate(typeof(Action<int, Thing>), fleet);
            var copies = ((List<Thing>)instantiate.Invoke(null, new object[] {
                doc.thingEntries, "boarding", null, true, false, false, null, capture }))
                .Select(t => t.TryGetComp<CompPrefabPawnSpawner>()).ToList();
            AccessTools.Method(fleetType, "RebindCrewMarkers").Invoke(fleet, null);
            int[] ids = copies.Select(m => m.parent.thingIDNumber).ToArray();
            Check(ids.All(identities.Add) && ((List<int>)Field("childThingIds").GetValue(copies[0]))
                .SequenceEqual(new[] {ids[2], ids[1]}) && (int)Field("leaderThingId").GetValue(copies[2]) == ids[0],
                "this import owns fresh marker identities and the source sibling order");
            Check(AccessTools.Method(markerType, "ResolveKind").Invoke(copies[0],new object[]{side}) == kind
                && AccessTools.Method(markerType, "ResolveFaction").Invoke(copies[0],new object[]{side}) == null
                && AccessTools.Method(markerType, "ResolveFaction").Invoke(copies[1],new object[]{side}) == player
                && AccessTools.Method(markerType, "ResolveFaction").Invoke(copies[2],new object[]{player}) == side
                && (bool)Field("unarmed").GetValue(copies[0]) && (bool)Field("promote").GetValue(copies[0])
                && Field("weaponDef").GetValue(copies[1]) == weapon, "authored kind, allegiance, loadout and succession survive Scribe");
            if (!expand) return copies;
            var ships = ids.Select(id => PawnAt(id + 100000).GetComp<CompPawnFleetCommand>().Vessel).ToList();
            for (int i = 0; i < copies.Count; i++) AccessTools.Method(fleetType, "PawnExpanded")
                .Invoke(fleet, new object[]{copies[i], ships[i]});
            var attached = new List<ShipBase>();
            var ordered = new List<ShipBase>();
            bool Attach(ShipBase parent, ShipBase child) { Check(parent == ships[0], "attach to this copy's leader"); attached.Add(child); return true; }
            void Order(ShipBase parent, ShipBase child) { Check(parent == ships[0], "order this copy's children"); ordered.Add(child); }
            AccessTools.Method(fleetType, "RestoreCrew").Invoke(fleet, new object[]{
                (Func<ShipBase, ShipBase, bool>)Attach, (Action<ShipBase, ShipBase>)Order });
            Check(attached.Count == 2 && attached.Contains(ships[1]) && attached.Contains(ships[2])
                && ordered.SequenceEqual(new[] {ships[2],ships[1]})
                && AccessTools.Field(typeof(ShipControlState), "task").GetValue(ships[1].Control).ToString() == "Fleet",
                "expanded crew restores each edge once, exact order and the selected follow task");
            return copies;
        }
        var edited = Export(Rebuild(original, false));
        Rebuild(edited, true);
        Rebuild(edited, true);

        var shuttleDef = new ThingDef { defName = "TestBoardingShuttle", category = ThingCategory.Building,
            thingClass = typeof(ThingWithComps), comps = new() { new CompProperties_SpaceShuttle() } };
        DefDatabase<ThingDef>.Add(shuttleDef);
        var shuttle = new ThingWithComps { def = shuttleDef, thingIDNumber = 2100330 };
        shuttle.InitializeComps();
        var task = AccessTools.Field(typeof(ShipControlState), "task");
        task.SetValue(shuttle.GetComp<CompSpaceShuttle>().Vessel.Control, Enum.Parse(task.FieldType, "Fleet"));
        Field("childThingIds").SetValue(lead, new List<int> {shuttle.thingIDNumber});
        var mixed = new List<MapPrefabThingEntry> {
            new() { def = def, stateXml = MapPrefabThingState.Capture(lead.parent) },
            new() { def = shuttleDef, stateXml = MapPrefabThingState.Capture(shuttle) } };
        for (int pass = 0; pass < 2; pass++)
        {
            var fleet = Activator.CreateInstance(fleetType, true);
            var capture = AccessTools.Method(fleetType, "Capture").CreateDelegate(typeof(Action<int, Thing>), fleet);
            var copies = (List<Thing>)instantiate.Invoke(null, new object[] {mixed, "mixed", null, true, false, false, null, capture});
            AccessTools.Method(fleetType, "RebindCrewMarkers").Invoke(fleet, null);
            var marker = copies[0].TryGetComp<CompPrefabPawnSpawner>();
            var child = copies[1].TryGetComp<CompSpaceShuttle>().Vessel;
            if (pass == 0)
            {
                mixed = copies.Select(t => new MapPrefabThingEntry { def = t.def, stateXml = MapPrefabThingState.Capture(t) }).ToList();
                continue;
            }
            var parent = PawnAt(2100339).GetComp<CompPawnFleetCommand>().Vessel;
            AccessTools.Method(fleetType, "PawnExpanded").Invoke(fleet, new object[]{marker, parent});
            bool Attach(ShipBase a, ShipBase b) => a == parent && b == child;
            void Order(ShipBase a, ShipBase b) => Check(a == parent && b == child, "mixed member order is local");
            AccessTools.Method(fleetType, "RestoreCrew").Invoke(fleet, new object[]{
                (Func<ShipBase, ShipBase, bool>)Attach, (Action<ShipBase, ShipBase>)Order });
            Check(task.GetValue(child.Control).ToString() == "Fleet", "ordinary escort retains follow across a kept personnel leader");
        }
    }

    static void CheckShipOrders(string gameRoot)
    {
        VanillaGameFixture.LoadStorageDefs(gameRoot, Check);
        NoErrors("native storage fixture");
        var strategyDef = (ThingDef)RuntimeHelpers.GetUninitializedObject(typeof(ThingDef));
        strategyDef.defName = "PrefabRegressionStrategyHolder";
        strategyDef.category = ThingCategory.Item;
        strategyDef.thingClass = typeof(ThingWithComps);
        strategyDef.stackLimit = 1;
        strategyDef.comps = new List<CompProperties> { new CompProperties_SpaceShuttle(),
            new CompProperties { compClass = typeof(CompPrefabRegressionCrew) } };
        CombatStrategy StrategyOf(ThingWithComps anchor) => (CombatStrategy)typeof(ShipCombatState)
            .GetField("strategy", BindingFlags.Instance | BindingFlags.NonPublic)
            .GetValue(anchor.GetComp<CompSpaceShuttle>().Vessel.Combat);
        DefDatabase<ThingDef>.Add(strategyDef);
        var a = new ThingWithComps { def = strategyDef, thingIDNumber = 2100230 };
        var b = new ThingWithComps { def = strategyDef, thingIDNumber = 2100231 };
        a.InitializeComps(); b.InitializeComps();
        StrategyOf(a).name = "heavy cruiser";
        StrategyOf(a).maneuverRules.Add(
            new CombatStrategyRule { name = "guard", maneuverCurves = new CombatManeuverCurves
            {
                distance = new CombatScoreCurve(true,
                    new CombatScorePoint(50f, -20f), new CombatScorePoint(120f, 40f))
            } });
        StrategyOf(b).name = "interceptor";
        StrategyOf(b).maneuverRules.Add(
            new CombatStrategyRule { name = "close", maneuverCurves = new CombatManeuverCurves
            {
                distance = new CombatScoreCurve(false,
                    new CombatScorePoint(10f, 30f), new CombatScorePoint(80f, -10f))
            } });
        StrategyOf(b).fireRules.Add(
            new CombatStrategyRule { name = "finish", finishingWeight = 4f });
        var sourceShip = a.GetComp<CompSpaceShuttle>().Vessel;
        sourceShip.FleetCommand.behavior = new FleetBehaviorGraph
        {
            initialStateId = "waiting",
            states = new List<FleetBehaviorState> {
                new FleetBehaviorState { id = "waiting" }, new FleetBehaviorState { id = "boarding" } }
        };
        sourceShip.FleetCommand.activeStateId = "boarding";
        FieldInfo factsField = AccessTools.Field(typeof(FleetCommandState), "nodeFacts");
        object facts = AccessTools.Method(typeof(FleetCommandState), "FactsForCurrentNode")
            .Invoke(sourceShip.FleetCommand, null);
        var hold = new SpacePose(UnityEngine.Vector3.forward, .375f);
        var berth = new IntVec3(17, 0, 9);
        var sourceRoot = new IntVec3(3, 0, 2);
        var savedFacts = new Dictionary<string, object> {
            { "stateId", "boarding" }, { "hasHoldPose", true }, { "holdPose", hold },
            { "dockObjectId", 4711 }, { "dockCell", berth }, { "dockRotation", Rot4.West },
            { "sourceRoot", sourceRoot } };
        foreach (var value in savedFacts)
            AccessTools.Field(factsField.FieldType, value.Key).SetValue(facts, value.Value);
        bool HasOriginalFacts(ShipBase ship) => factsField.GetValue(ship.FleetCommand) is object loaded
            && savedFacts.All(value => Equals(value.Value,
                AccessTools.Field(factsField.FieldType, value.Key).GetValue(loaded)));
        var cargo = VanillaGameFixture.Cargo;
        var waiting = sourceShip.FleetCommand.behavior.State("waiting").config.cargoFilter;
        var boarding = sourceShip.FleetCommand.behavior.State("boarding").config.cargoFilter;
        boarding.GetStoreSettings().filter.SetAllow(cargo, false);
        bool CargoRulesPreserved(ShipBase ship) =>
            ship.FleetCommand.behavior.State("waiting").config.cargoFilter.GetStoreSettings().filter.Allows(cargo)
            && !ship.FleetCommand.behavior.State("boarding").config.cargoFilter.GetStoreSettings().filter.Allows(cargo);
        Check(waiting.GetStoreSettings().filter.Allows(cargo) && !boarding.GetStoreSettings().filter.Allows(cargo),
            "fleet nodes can inherit and override the native default cargo filter independently");
        FieldInfo task = AccessTools.Field(typeof(ShipControlState), "task");
        task.SetValue(sourceShip.Control, Enum.Parse(task.FieldType, "Fleet"));
        var secondShip = b.GetComp<CompSpaceShuttle>().Vessel;
        var pawnDef = new ThingDef { defName = "PrefabRegressionPassenger", category = ThingCategory.Pawn,
            thingClass = typeof(PrefabRegressionPassenger), comps = new List<CompProperties> { new CompProperties_PawnFleetCommand() } };
        DefDatabase<ThingDef>.Add(pawnDef);
        var passenger = new PrefabRegressionPassenger { def = pawnDef, thingIDNumber = 2100232 };
        passenger.InitializeComps();
        a.GetComp<CompPrefabRegressionCrew>().passenger = passenger;
        var crewId = passenger.GetComp<CompPawnFleetCommand>().Vessel.Identity;
        sourceShip.FleetCommand.members = new List<FleetMemberLink> { new FleetMemberLink(crewId) };
        secondShip.FleetCommand.members = new List<FleetMemberLink> { new FleetMemberLink(sourceShip.Identity),
            new FleetMemberLink(new DriveSubject(0, 99999, true)) };
        FieldInfo navigation = AccessTools.Field(typeof(ShipControlState), "navigationTarget");
        var waypoint = Activator.CreateInstance(navigation.FieldType);
        FieldInfo reference = AccessTools.Field(navigation.FieldType, "ReferenceObjectId");
        reference.SetValue(waypoint, 4711);
        navigation.SetValue(secondShip.Control, waypoint);
        task.SetValue(secondShip.Control, Enum.Parse(task.FieldType, "Navigate"));
        var twoShipEntries = new List<MapPrefabThingEntry>
        {
            new MapPrefabThingEntry { def = strategyDef, stateXml = (string)Call("Capture", a) },
            new MapPrefabThingEntry { def = strategyDef, stateXml = (string)Call("Capture", b) }
        };
        var originals = new List<Thing> { a, b };
        string savePath = Path.Combine(RegressionCaseRunner.DirectoryForCase, "ship-orders.xml");
        Scribe.saver.InitSaving(savePath, "fixture");
        Scribe_Collections.Look(ref originals, "ships", LookMode.Deep);
        Scribe.saver.FinalizeSaving();
        List<Thing> restoredShips = null;
        Scribe.loader.InitLoading(savePath);
        Scribe_Collections.Look(ref restoredShips, "ships", LookMode.Deep);
        Scribe.loader.FinalizeLoading();
        var ordinary = restoredShips.Select(t => t.TryGetComp<CompSpaceShuttle>().Vessel).ToArray();
        Check(HasOriginalFacts(ordinary[0]), "ordinary Scribe preserves the confirmed berth and hold pose");
        Check(CargoRulesPreserved(ordinary[0]) && ordinary[0].FleetCommand.activeStateId == "boarding"
            && task.GetValue(ordinary[0].Control).ToString() == "Fleet"
            && task.GetValue(ordinary[1].Control).ToString() == "Navigate"
            && Equals(reference.GetValue(navigation.GetValue(ordinary[1].Control)), 4711),
            "ordinary Scribe restores both the active fleet node and a confirmed navigation target");
        foreach (var entry in twoShipEntries)
            AccessTools.Method(exportBackend, "OmitInstanceOrders").Invoke(null, new object[] { entry });
        var exported = new System.Xml.XmlDocument();
        exported.LoadXml(twoShipEntries[0].stateXml);
        Check(exported.SelectSingleNode("/*/fleetCommand/behavior/initialStateId")?.InnerText == "waiting"
            && exported.SelectSingleNode("/*/control/task")?.InnerText == "Fleet"
            && exported.SelectSingleNode("/*/fleetCommand/activeStateId|/*/fleetCommand/nodeFacts") == null
            && sourceShip.FleetCommand.activeStateId == "boarding" && HasOriginalFacts(sourceShip)
            && task.GetValue(sourceShip.Control).ToString() == "Fleet",
            "prefab XML preserves the initial state and omits the running orders without mutating the source");
        exported.LoadXml(twoShipEntries[1].stateXml);
        Check(exported.SelectSingleNode("/*/control/task|/*/control/navigationTarget") == null
            && ReferenceEquals(navigation.GetValue(secondShip.Control), waypoint)
            && task.GetValue(secondShip.Control).ToString() == "Navigate",
            "export omits the source waypoint while the original ship keeps navigating");
        List<ThingWithComps> CloneFleet(List<MapPrefabThingEntry> entries, int placedOwner = 0)
        {
            var type = exportBackend.GetNestedType("PrefabFleet", BindingFlags.NonPublic);
            var batch = Activator.CreateInstance(type, true);
            var capture = (Action<int, Thing>)AccessTools.Method(type, "Capture").CreateDelegate(typeof(Action<int, Thing>), batch);
            var instantiate = state.GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
                .Single(m => m.Name == "Instantiate" && m.GetParameters().Last().ParameterType == typeof(Action<int, Thing>));
            var copies = ((List<Thing>)instantiate.Invoke(null, new object[] {entries, "fleet", null, true, false, false, null, capture}))
                .Cast<ThingWithComps>().ToList();
            foreach (var copy in copies)
                if (copy.GetComp<CompDeltaVPilotConsole>() is { } console)
                    console.shipId = placedOwner;
            // This Scribe fixture has no live Map. Observe the exact identities handed to fleet attachment.
            bool Attach(ShipBase leader, ShipBase member)
            {
                Check(task.GetValue(member.Control).ToString() == "Drift", "attachment precedes fleet task restoration");
                (leader.FleetCommand.members ??= new List<FleetMemberLink>()).Add(new FleetMemberLink(member.Identity));
                return true;
            }
            AccessTools.Method(type, "Restore").Invoke(batch, new object[] { (Func<ShipBase, ShipBase, bool>)Attach });
            return copies;
        }
        var pairOne = CloneFleet(twoShipEntries);
        var pairTwo = CloneFleet(twoShipEntries);
        foreach (var pair in new[] {pairOne, pairTwo})
        {
            var escort = pair[0].GetComp<CompSpaceShuttle>().Vessel;
            var leader = pair[1].GetComp<CompSpaceShuttle>().Vessel;
            var crew = pair[0].GetComp<CompPrefabRegressionCrew>().passenger.GetComp<CompPawnFleetCommand>().Vessel;
            Check(leader.FleetCommand.members.Single().Subject == escort.Identity
                && escort.FleetCommand.members.Single().Subject == crew.Identity
                && task.GetValue(crew.Control).ToString() == "Drift" && crew.Identity != crewId,
                "carrier, escort and nested crew map only to this copy, preserving independent crew task");
        }
        var alone = CloneFleet(twoShipEntries.Take(1).ToList())[0].GetComp<CompSpaceShuttle>().Vessel;
        Check(task.GetValue(alone.Control).ToString() == "Drift", "an escort without its source carrier is independent");
        var consoleDef = new ThingDef { defName = "PrefabRegressionCarrierConsole", category = ThingCategory.Building,
            thingClass = typeof(ThingWithComps), comps = new List<CompProperties> { new CompProperties_DeltaVPilotConsole() } };
        DefDatabase<ThingDef>.Add(consoleDef);
        var consoleAnchor = new ThingWithComps { def = consoleDef, thingIDNumber = 2100240 };
        consoleAnchor.InitializeComps();
        var sourceConsole = consoleAnchor.GetComp<CompDeltaVPilotConsole>();
        sourceConsole.isMain = true;
        sourceConsole.shipId = 200;
        sourceConsole.fleetCommand.members = new List<FleetMemberLink> { new FleetMemberLink(sourceShip.Identity) };
        var convoy = new List<MapPrefabThingEntry>(twoShipEntries) {
            new MapPrefabThingEntry { def = consoleDef, stateXml = (string)Call("Capture", consoleAnchor) } };
        secondShip.FleetCommand.members = new List<FleetMemberLink> { new FleetMemberLink(new DriveSubject(0, sourceConsole.shipId)) };
        convoy[1] = new MapPrefabThingEntry { def = strategyDef, stateXml = (string)Call("Capture", b) };
        AccessTools.Method(exportBackend, "OmitInstanceOrders").Invoke(null, new object[] { convoy[1] });
        foreach (int placedOwner in new[] { 301, 302 })
        {
            var copies = CloneFleet(convoy, placedOwner);
            var placed = copies[2].GetComp<CompDeltaVPilotConsole>();
            Check(copies[1].GetComp<CompSpaceShuttle>().Vessel.FleetCommand.members.Single().Subject ==
                new DriveSubject(0, placedOwner) && placed.fleetCommand.members.Single().Subject ==
                copies[0].GetComp<CompSpaceShuttle>().Vessel.Identity,
                "both edges of a foundation node use the placed structure identity");
        }
        Check(new[] { pairOne[0], pairTwo[0] }.All(anchor =>
            CargoRulesPreserved(anchor.GetComp<CompSpaceShuttle>().Vessel)
            && factsField.GetValue(anchor.GetComp<CompSpaceShuttle>().Vessel.FleetCommand) == null
            && anchor.GetComp<CompSpaceShuttle>().Vessel.FleetCommand.activeStateId == "waiting"
            && task.GetValue(anchor.GetComp<CompSpaceShuttle>().Vessel.Control).ToString() == "Fleet"),
            "two independent prefab instances follow their own carrier from the graph initial state");
        Check(pairOne.Count == 2 && pairTwo.Count == 2
            && StrategyOf(pairOne[0]).name == "heavy cruiser"
            && StrategyOf(pairOne[1]).name == "interceptor"
            && StrategyOf(pairTwo[0]).maneuverRules[0].name == "guard"
            && StrategyOf(pairTwo[0]).maneuverRules[0]
                .maneuverCurves.distance.points[1].x == 120f
            && StrategyOf(pairTwo[1]).maneuverRules[0]
                .maneuverCurves.distance.points[0].x == 10f
            && StrategyOf(pairTwo[1]).fireRules[0].name == "finish",
            "two independent comp strategies survive repeated prefab instantiation");
        StrategyOf(pairOne[0]).name = "edited instance";
        StrategyOf(pairOne[0]).maneuverRules[0]
            .maneuverCurves.distance.points[1].y = 99f;
        Check(StrategyOf(pairTwo[0]).name == "heavy cruiser"
            && StrategyOf(pairTwo[0]).maneuverRules[0]
                .maneuverCurves.distance.points[1].y == 40f
            && StrategyOf(a).name == "heavy cruiser",
            "repeated prefab instances do not share strategy objects");
        string strategiesPath = Path.Combine(RegressionCaseRunner.DirectoryForCase, "prefab-strategies.xml");
        List<Thing> strategySaved = pairOne.Cast<Thing>().ToList();
        Scribe.saver.InitSaving(strategiesPath, "fixture");
        Scribe_Collections.Look(ref strategySaved, "things", LookMode.Deep);
        Scribe.saver.FinalizeSaving();
        List<Thing> strategyRestored = null;
        Scribe.loader.InitLoading(strategiesPath);
        Scribe_Collections.Look(ref strategyRestored, "things", LookMode.Deep);
        Scribe.loader.FinalizeLoading();
        Check(strategyRestored.Count == 2
            && StrategyOf(((ThingWithComps)strategyRestored[0])).name == "edited instance"
            && StrategyOf(((ThingWithComps)strategyRestored[0])).maneuverRules[0].maneuverCurves.distance.points[1].y == 99f
            && StrategyOf(((ThingWithComps)strategyRestored[1])).name == "interceptor",
            "ordinary Scribe reload preserves distinct strategies");
        Type files = typeof(CompShipCombatAI).Assembly.GetType("DeltaV.CombatStrategyFile");
        MethodInfo import = files.GetMethod("ImportFrom", BindingFlags.Static | BindingFlags.NonPublic);
        string validFile = Path.Combine(RegressionCaseRunner.DirectoryForCase, "combat-strategy-valid.xml");
        string invalidFile = Path.Combine(RegressionCaseRunner.DirectoryForCase, "combat-strategy-invalid.xml");
        var serializer = new System.Xml.Serialization.XmlSerializer(typeof(CombatStrategy));
        using (var output = File.Create(validFile)) serializer.Serialize(output,
            StrategyOf(pairTwo[1]));
        var imported = (CombatStrategy)import.Invoke(null, new object[] { RegressionCaseRunner.DirectoryForCase, validFile });
        Check(imported.name == "interceptor" && !ReferenceEquals(imported,
            StrategyOf(pairTwo[1]))
            && imported.maneuverRules[0].maneuverCurves.distance.points[0].x == 10f,
            "standalone XML import yields an independent strategy snapshot");
        File.WriteAllText(invalidFile, "<CombatStrategy><format>999</format></CombatStrategy>");
        CombatStrategy selectedBefore = StrategyOf(pairOne[0]);
        bool rejected = false;
        try { import.Invoke(null, new object[] { RegressionCaseRunner.DirectoryForCase, invalidFile }); }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidDataException)
        { rejected = true; }
        Check(rejected && ReferenceEquals(StrategyOf(pairOne[0]),
            selectedBefore), "invalid import leaves the selected comp strategy untouched");
        NoErrors("strategy Scribe resolves the loaded Mod assembly");
    }
}

public sealed class CompPrefabRegressionFilter : ThingComp
{
    public ThingFilter filter = new ThingFilter();
    public override void PostExposeData() => Scribe_Deep.Look(ref filter, "fixtureFilter");
}

public sealed class CompPrefabRegressionCrew : ThingComp
{
    public PrefabRegressionPassenger passenger;
    public override void PostExposeData() => Scribe_Deep.Look(ref passenger, "passenger");
}

// Exercise a deep Pawn identity and its real fleet comp without the unrelated pawn health/AI systems.
public sealed class PrefabRegressionPassenger : Pawn
{
    public override void ExposeData()
    {
        Scribe_Defs.Look(ref def, "def");
        string id = Scribe.mode == LoadSaveMode.Saving ? ThingID : null;
        Scribe_Values.Look(ref id, "id");
        if (Scribe.mode == LoadSaveMode.LoadingVars)
        {
            ThingID = id;
            InitializeComps();
        }
        GetComp<CompPawnFleetCommand>().PostExposeData();
    }
}

public sealed class CompPrefabRegressionReference : ThingComp
{
    public Thing target;
    public Verb verb;
    public override void PostExposeData()
    {
        Scribe_References.Look(ref target, "fixtureTarget");
        Scribe_References.Look(ref verb, "fixtureVerb");
    }
}
