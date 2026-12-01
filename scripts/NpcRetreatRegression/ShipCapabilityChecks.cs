using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using DeltaV;
using RimWorld;
using UnityEngine;
using Verse;

internal static partial class Program
{
    sealed class EmptyComp : ThingComp { }
    sealed class ExtendedPilotConsole : CompPilotConsole { }
    sealed class ExtendedDeltaVPilotConsole : CompDeltaVPilotConsole { }
    sealed class CopilotFacility : CompGravshipFacility { }
    sealed class ExtendedShuttle : CompShuttle { }
    sealed class ExtendedLaunchable : CompLaunchable { }
    // A third-party hull provider exercises the production object aggregation paths.
    sealed class ExtendedHull : ShuttleShip
    {
        public int roleReads, weaponReads;
        public ExtendedHull(CompSpaceShuttle hull) : base(hull) { }
        public override SpaceObjectTag RolesIn(SpaceObject container)
        { roleReads++; return base.RolesIn(container); }
        protected override IEnumerable<CompSpaceWeapon> CollectWeapons()
        { weaponReads++; return base.CollectWeapons(); }
        public override IEnumerable<SpaceCollisionCell> CollisionCells => base.CollisionCells.Concat(
            new[] { new SpaceCollisionCell(new IntVec3(4, 0, 4), SpaceCellKind.Substructure, null) });
    }
    sealed class ExtendedHullComp : CompSpaceShuttle
    {
        ExtendedHull ship;
        public int discoveryReads;
        public override ShipBase Vessel { get { discoveryReads++; return ship ??= new ExtendedHull(this); } }
    }

    sealed class ScopedFoundation : FoundationShip
    {
        public Thing member;
        public ScopedFoundation(Ship ship) : base(ship) { }
        public override bool Contains(Thing thing) => thing == Anchor || thing == member;
        public override IEnumerable<IntVec3> HullCells => new[] { Anchor.Position, member.Position };
    }
    sealed class ProviderObject : MapSpaceObject
    {
        public ShipBase member;
        public ProviderObject(int id, Map map, SpacePose pose, ShipBase member) : base(id, map, pose)
        { this.member = member; }
        public override IEnumerable<ShipBase> Ships { get { yield return member; } }
    }

    static void CheckPilotConsoleDefIntegration()
    {
        var patch = typeof(DeltaVMod).Assembly.GetType("DeltaV.Patch_PilotConsoleDefs", true);
        var addConsole = (Action<ThingDef>)patch.GetMethod("AddMissingConsoleComponent", Private)
            .CreateDelegate(typeof(Action<ThingDef>));

        ThingDef ConsoleDef(string name, Type consoleType)
        {
            var def = TestBuildingDef(name);
            def.thingClass = typeof(Building);
            def.comps.Add(new CompProperties_GravshipFacility { compClass = consoleType });
            return def;
        }

        var vanilla = ConsoleDef("PilotConsole", typeof(CompPilotConsole));
        var vanillaFacility = vanilla.comps[0];
        var combatAI = new CompProperties_ShipCombatAI();
        vanilla.comps.Add(combatAI);
        addConsole(vanilla);
        addConsole(vanilla);
        Check(vanilla.comps.Count == 3 && vanilla.comps[0] == vanillaFacility && vanilla.comps[1] == combatAI
            && vanilla.comps[2] is CompProperties_DeltaVPilotConsole,
            "vanilla console gets exactly one Delta-V component and retains its facility and tactical AI");

        var extended = ConsoleDef("ExtendedPilotConsole", typeof(ExtendedPilotConsole));
        addConsole(extended);
        Check(extended.comps.Count == 2 && extended.HasComp<CompDeltaVPilotConsole>(),
            "a third-party building with a pilot component subclass gets Delta-V piloting");

        var configured = ConsoleDef("ConfiguredPilotConsole", typeof(CompPilotConsole));
        var configuredComponent = new CompProperties_DeltaVPilotConsole();
        configured.comps.Add(configuredComponent);
        addConsole(configured);
        Check(configured.comps.Count == 2 && configured.comps[1] == configuredComponent,
            "explicit Delta-V console properties are kept without a duplicate");

        var custom = ConsoleDef("CustomPilotConsole", typeof(CompPilotConsole));
        var customComponent = new CompProperties(typeof(ExtendedDeltaVPilotConsole));
        custom.comps.Add(customComponent);
        addConsole(custom);
        Check(custom.comps.Count == 2 && custom.comps[1] == customComponent,
            "a custom Delta-V console component subclass prevents adding another component");

        var copilot = ConsoleDef("VGE_CopilotConsole", typeof(CopilotFacility));
        addConsole(copilot);
        Check(copilot.comps.Count == 1 && !copilot.HasComp<CompDeltaVPilotConsole>(),
            "a VGE-style copilot facility is skipped");

        var building = ConsoleDef("EligibleBuildingWithSharedComps", typeof(CompPilotConsole));
        var nonBuilding = TestBuildingDef("NonBuildingWithSharedComps");
        nonBuilding.category = ThingCategory.Item;
        nonBuilding.thingClass = typeof(ThingWithComps);
        nonBuilding.comps = building.comps;
        addConsole(nonBuilding);
        addConsole(building);
        Check(nonBuilding.comps.Count == 1 && !nonBuilding.HasComp<CompDeltaVPilotConsole>()
            && building.HasComp<CompDeltaVPilotConsole>(),
            "a non-building Def is skipped even when it shares a pilot comp list with an eligible building");
    }

    static void CheckShuttleDefIntegration()
    {
        var patch = typeof(DeltaVMod).Assembly.GetType("DeltaV.Patch_ShuttleDefs", true);
        var addShuttle = (Func<ThingDef, bool>)patch.GetMethod("AddMissingShuttleComponent", Private)
            .CreateDelegate(typeof(Func<ThingDef, bool>));

        ThingDef ShuttleDef(string name, Type shuttleType, Type launchableType)
        {
            var def = TestBuildingDef(name);
            def.thingClass = typeof(Building);
            def.comps.Add(new CompProperties_Transporter { massCapacity = 500f });
            if (shuttleType != null) def.comps.Add(new CompProperties_GravshipFacility { compClass = shuttleType });
            if (launchableType != null) def.comps.Add(new CompProperties_GravshipFacility { compClass = launchableType });
            return def;
        }

        StatDef originalMass = StatDefOf.Mass;
        List<ShuttleThrusterConfig> injected = null;
        try
        {
            StatDefOf.Mass = new StatDef { defName = "ShuttleAdaptationMass" };
            var vanilla = ShuttleDef("PassengerShuttle", typeof(CompShuttle), typeof(CompLaunchable));
            vanilla.size = new IntVec2(3, 5);
            vanilla.statBases = new List<StatModifier> { new StatModifier { stat = StatDefOf.Mass, value = 125f } };
            Check(addShuttle(vanilla) && !addShuttle(vanilla) && vanilla.comps.Count == 6
                && vanilla.comps[3] is CompProperties_StructureMass && vanilla.comps[4] is CompProperties_SpaceShuttle
                && vanilla.comps[5] is CompProperties_ShipCombatAI,
                "a vanilla-style shuttle gets exactly one structure mass, shuttle and tactical AI component");
            injected = ((CompProperties_SpaceShuttle)vanilla.comps[4]).virtualThrusters;
        }
        finally { StatDefOf.Mass = originalMass; }

        var extended = ShuttleDef("ExtendedShuttle", typeof(ExtendedShuttle), typeof(ExtendedLaunchable));
        Check(addShuttle(extended) && extended.comps.Count == 6 && extended.HasComp<CompSpaceShuttle>()
            && ((CompProperties_SpaceShuttle)extended.comps[4]).virtualThrusters?[0].force.x == 1560f,
            "a 1x1 third-party shuttle without Mass uses 20 dry mass and enough thrust for its 500 payload capacity");

        var configured = ShuttleDef("ConfiguredShuttle", typeof(CompShuttle), typeof(CompLaunchable));
        var configuredComponent = new CompProperties_SpaceShuttle
            { virtualThrusters = new List<ShuttleThrusterConfig> { new ShuttleThrusterConfig() } };
        configured.comps.Add(configuredComponent);
        Check(!addShuttle(configured) && configured.comps.Count == 4 && configured.comps[3] == configuredComponent,
            "explicit Delta-V shuttle properties are kept without duplicates or extra components");

        var custom = ShuttleDef("CustomShuttle", typeof(CompShuttle), typeof(CompLaunchable));
        var customComponent = new CompProperties { compClass = typeof(ExtendedHullComp) };
        custom.comps.Add(customComponent);
        Check(!addShuttle(custom) && custom.comps.Count == 4 && custom.comps[3] == customComponent,
            "a custom Delta-V shuttle component subclass prevents adaptation");

        var crashed = ShuttleDef("ShuttleCrashed_Exitable", typeof(CompShuttle), null);
        Check(!addShuttle(crashed) && crashed.comps.Count == 2 && !crashed.HasComp<CompSpaceShuttle>(),
            "a shuttle-classified container without a launchable, such as a crashed shuttle, is skipped");

        var pod = ShuttleDef("LaunchableWithoutShuttle", null, typeof(CompLaunchable));
        Check(!addShuttle(pod) && pod.comps.Count == 2, "a launchable without a shuttle component is skipped");

        var building = ShuttleDef("EligibleShuttleWithSharedComps", typeof(CompShuttle), typeof(CompLaunchable));
        var nonBuilding = TestBuildingDef("NonBuildingWithSharedShuttleComps");
        nonBuilding.category = ThingCategory.Item;
        nonBuilding.thingClass = typeof(ThingWithComps);
        nonBuilding.comps = building.comps;
        addShuttle(nonBuilding);
        addShuttle(building);
        Check(nonBuilding.comps.Count == 3 && !nonBuilding.HasComp<CompSpaceShuttle>()
            && building.HasComp<CompSpaceShuttle>(),
            "a non-building Def is skipped even when it shares a shuttle comp list with an eligible building");

        foreach (string version in new[] { "1.6", "1.7" })
        {
            XDocument xmlPatch = XDocument.Load($"{version}/Patches/DeltaV_Shuttle.xml");
            Check(!xmlPatch.Descendants("Operation").Any(o =>
                    (string)o.Element("xpath") == "/Defs/ThingDef[defName=\"PassengerShuttle\"]/comps"),
                version + " vanilla shuttle patch leaves all Delta-V components to generic injection");
            XElement boarding = XDocument.Load($"{version}/Defs/SpaceCombat/DeltaV_ShuttlesAndMoonPool.xml")
                .Descendants("ThingDef").Single(x => (string)x.Element("defName") == "DeltaV_ShuttleBoarding");
            Check((string)boarding.Attribute("ParentName") == "PassengerShuttle"
                    && boarding.Element("terrainAffordanceNeeded") == null
                    && boarding.Element("researchPrerequisites") == null,
                version + " boarding shuttle inherits vanilla terrain support and research requirements");
            XElement boardingStats = boarding.Element("statBases");
            XElement boardingCost = boarding.Element("costList");
            Check((float?)boardingStats?.Element("WorkToBuild") == 60000f
                    && (int?)boardingCost?.Element("Steel") == 300
                    && (int?)boardingCost?.Element("Plasteel") == 250
                    && (int?)boardingCost?.Element("ComponentIndustrial") == 8
                    && (int?)boardingCost?.Element("ComponentSpacer") == 2
                    && (int?)boardingCost?.Element("ShuttleEngine") == 1,
                version + " boarding shuttle keeps its authored construction work and material cost");
            string[] classes = boarding.Element("comps").Elements("li")
                .Select(li => (string)li.Attribute("Class")).ToArray();
            Check(classes.Take(3).SequenceEqual(new[] { "DeltaV.CompProperties_StructureMass",
                    "DeltaV.CompProperties_SpaceShuttle", "DeltaV.CompProperties_ShipCombatAI" }),
                version + " boarding shuttle explicitly owns mass, flight and tactical components");
            List<Vector2> forces = boarding.Descendants("virtualThrusters").Elements("li")
                .Select(li => ReadVector((string)li.Element("force"))).ToList();
            Check(forces.Count == 6 && Near(forces[0], 1080f, 0f) && Near(forces[1], 1080f, 0f)
                    && Near(forces[2], -760f, -760f)
                    && Near(forces[4], 600f, -2760f),
                version + " boarding shuttle preserves its authored layout at the 12/3 acceleration baseline");
        }

        bool Near(Vector2 actual, float x, float y) =>
            Mathf.Abs(actual.x - x) < 1e-3f && Mathf.Abs(actual.y - y) < 1e-3f;
        Vector2 ReadVector(string text)
        {
            string[] values = text.Trim('(', ')').Split(',');
            return new Vector2(float.Parse(values[0], System.Globalization.CultureInfo.InvariantCulture),
                float.Parse(values[1], System.Globalization.CultureInfo.InvariantCulture));
        }
        bool Balanced(List<ShuttleThrusterConfig> table)
        {
            Vector2 net = Vector2.zero;
            float torque = 0f;
            foreach (ShuttleThrusterConfig thruster in table)
            {
                net += thruster.force;
                torque += thruster.position.x * thruster.force.y - thruster.position.y * thruster.force.x;
            }
            return net.sqrMagnitude < 1e-3f && Mathf.Abs(torque) < 1e-3f;
        }
        // The nose-starboard and tail-port pair is the yaw couple; inertia matches ShipPhysics.MassIndex.AddBuilding.
        float Yaw(List<ShuttleThrusterConfig> table, IntVec2 size, float mass) =>
            (table[4].position.x * table[4].force.y + table[5].position.x * table[5].force.y)
            / (mass * (size.x * size.x + size.z * size.z) / 12f);
        var vanillaSize = new IntVec2(3, 5);
        float referenceYaw = 144f / (125f * 34f / 12f) * 7.5f;
        List<ShuttleThrusterConfig> layout = ShuttleThrusterLayouts.DeriveDefault(vanillaSize, 125f, 500f);
        bool VanillaTable(List<ShuttleThrusterConfig> table) => table != null && table.Count == 8
            && Near(table[0].position, -2.25f, 0f) && Near(table[0].force, 1875f, 0f)
            && Near(table[1].position, 2.25f, 0f) && Near(table[1].force, -1875f, 0f)
            && Near(table[2].position, 0f, -1.25f) && Near(table[2].force, 0f, 468.75f)
            && Near(table[3].position, 0f, 1.25f) && Near(table[3].force, 0f, -468.75f)
            && Near(table[4].position, 2.25f, -1.25f) && Near(table[4].force, 0f, 240f)
            && Near(table[5].position, -2.25f, 1.25f) && Near(table[5].force, 0f, -240f)
            && Near(table[6].position, 2.25f, 1.25f) && Near(table[6].force, 0f, -240f)
            && Near(table[7].position, -2.25f, -1.25f) && Near(table[7].force, 0f, 240f);
        Check(VanillaTable(injected) && Balanced(injected)
            && Mathf.Abs(Yaw(injected, vanillaSize, 125f) - referenceYaw) < 1e-4f,
            "generic injection gives the 125/500 vanilla shuttle 1875 main thrust and proportionally scaled side/yaw authority");

        Check(VanillaTable(layout) && Balanced(layout)
            && Mathf.Abs(Yaw(layout, vanillaSize, 125f) - referenceYaw) < 1e-4f,
            "the pure layout generator reproduces the same 125/500 vanilla baseline");

        var heavy = ShuttleThrusterLayouts.DeriveDefault(vanillaSize, 250f, 500f);
        Check(Mathf.Approximately(heavy[0].force.x, 3000f)
            && Mathf.Approximately(heavy[2].force.y, 750f)
            && Mathf.Approximately(heavy[4].force.y, 384f)
            && Near(heavy[0].position, -2.25f, 0f) && Balanced(heavy)
            && Mathf.Approximately(ShuttleThrusterLayouts.RequiredMainThrust(250f, 500f), 3000f),
            "the empty-mass constraint controls a 250/500 shuttle while side and yaw keep their legacy ratios");

        var small = ShuttleThrusterLayouts.DeriveDefault(new IntVec2(1, 1), 20f, 60f);
        Check(small.All(t => Mathf.Abs(t.position.x) <= 0.5f && Mathf.Abs(t.position.y) <= 0.5f
                && t.force.magnitude > 0f) && Balanced(small)
            && Mathf.Approximately(small[0].force.x, 240f)
            && Mathf.Approximately(ShuttleThrusterLayouts.DefaultHullMass(new IntVec2(1, 1)), 20f),
            "a 1x1 20/60 hull keeps every thruster inside its footprint and supplies 240 main thrust");

        var body = (Building)Raw(typeof(Building));
        body.def = ShuttleDef("AuthoredHull", typeof(CompShuttle), typeof(CompLaunchable));
        body.def.size = vanillaSize;
        // An authored component without a table is propulsion-less, as for an EVA whose thrusters did not apply.
        Check(new CompSpaceShuttle { parent = body, props = new CompProperties_SpaceShuttle() }.ThrusterLayout == null
            && new CompSpaceShuttle { parent = body, props = new CompProperties_EvaSuit() }.ThrusterLayout == null,
            "a component authored without a table stays propulsion-less");

        var authored = new CompProperties_SpaceShuttle
            { virtualThrusters = new List<ShuttleThrusterConfig> { new ShuttleThrusterConfig() } };
        Check(ReferenceEquals(new CompSpaceShuttle { parent = body, props = authored }.ThrusterLayout,
                authored.virtualThrusters)
            && ReferenceEquals(new CompSpaceShuttle
                { parent = body, props = new CompProperties_SpaceShuttle { virtualThrusters = injected } }.ThrusterLayout,
                injected),
            "an authored or injected table is read as written through the ordinary component path");
    }

    static void CheckShipCapabilities(UniverseManager universe, Faction player)
    {
        CheckPilotConsoleDefIntegration();
        CheckShuttleDefIntegration();
        Map map = TestMap(1100);
        var hull = new ExtendedHullComp { props = new CompProperties_SpaceShuttle
        {
            virtualThrusters = new List<ShuttleThrusterConfig>
            {
                new ShuttleThrusterConfig { position = new Vector2(1, 0), force = new Vector2(0, 17) },
                new ShuttleThrusterConfig { position = new Vector2(-1, 0), force = new Vector2(0, -9) }
            }
        }};
        AddTestHull(map, player, 1101, hull);
        var ship = (ExtendedHull)hull.Vessel;
        var obj = new MapSpaceObject(1100, map, new SpacePose(Vector3.forward, 0));
        universe.objects.Add(obj);
        Check(obj.baseTag == SpaceObjectTag.Container && ship.CanDriveIn(obj)
            && obj.HasTag(SpaceObjectTag.Ship | SpaceObjectTag.Shuttle) && obj.InterceptionEligible,
            "hull interface supplies the cached Shuttle PD role without a special object type");
        int reads = ship.roleReads;
        for (int i = 0; i < 100; i++) _ = obj.InterceptionEligible;
        Check(ship.roleReads == reads, "repeated point-defense filters read object tags without rescanning ships");
        Check(!obj.Weapons.Any() && !ship.Weapons.Any(), "default shuttle exposes an empty weapon capability");
        var members = obj.Ships;
        _ = ShipRegistry.ShipByIdentity(ship.Identity);
        int discoveries = hull.discoveryReads, weaponReads = ship.weaponReads;
        for (int i = 0; i < 100; i++)
        {
            _ = obj.Weapons.Count();
            _ = ShipRegistry.ShipByIdentity(ship.Identity);
        }
        Check(ReferenceEquals(members, obj.Ships) && hull.discoveryReads == discoveries
            && ship.weaponReads == weaponReads,
            "repeated identity and weapon queries reuse member discovery and equipment caches");
        Check(ship.Transfer.console == null && ship.Transfer.body == hull.parent
            && ship.Transfer.ownerId == 0 && !ship.Transfer.includeTerrain,
            "shuttle supplies its body and terrain policy; compact sizing is shared by all ships");
        var transition = (ShipFlightTransitionService)Raw(typeof(ShipFlightTransitionService));
        Set(typeof(ShipFlightTransitionService), transition, "dockingCleanupMaps",
            new HashSet<Map>());
        transition.RegisterDockingCleanup(map);
        Check(transition.HasLandedTargetAwaitingCleanup && transition.FreeFlightTransitionPending(),
            "shuttle transfer holds the common lifecycle gate until source cleanup");
        transition.FinishDockingCleanup(map);
        Check(!transition.FreeFlightTransitionPending(), "cleared transfer releases the common lifecycle gate");
        var layout = obj.MotionInfo.thrusters.ToList();
        Vector2 center = ship.HullCenter - SpaceTransform.ShipLocalOrigin(map);
        Check(layout.Count == 2 && Math.Abs(layout[0].thrust - 17) < 0.001f
            && Math.Abs(layout[1].thrust - 9) < 0.001f
            && (layout[0].localPos - center - SpaceTransform.Rotate(new Vector2(1, 0), ship.FrameAngle)).sqrMagnitude < 0.0001f,
            "object physics consumes the hull XML layout with its actual frame and asymmetric forces");
        var numeric = DriveSnapshot.Capture(obj.MotionInfo, obj.PrimaryDriver);
        Check(numeric.positions.SequenceEqual(layout.Select(t => t.localPos))
            && numeric.forces.SequenceEqual(layout.Select(t => t.thrust)),
            "archive captures the same provider layout used by live object physics");
        hull.ShuttleProps.virtualThrusters[0].force = new Vector2(0, 31);
        Current.Game.GetComponent<UniverseManager>().ShipStructure.InvalidateAll();
        Check(Math.Abs(obj.MotionInfo.thrusters.First().thrust - 31) < 0.001f,
            "structure invalidation rebuilds provider propulsion instead of retaining a stale virtual array");

        var gun = new CompSpaceWeapon { parent = hull.parent, props = new CompProperties_SpaceWeapon() };
        AddFixtureComponents(hull.parent, gun);
        _ = obj.Weapons.Count();
        Current.Game.GetComponent<UniverseManager>().ShipStructure.InvalidateAll();
        Check(obj.Weapons.Single() == gun && SpaceWeaponService.WeaponsOn(ship).Single() == gun,
            "mod-added hull weapon reaches both object aggregation and the shared ship fire-control entry");
        var other = new Building { def = TestBuildingDef("debris"), thingIDNumber = 1102 };
        other.SetFactionDirect(player);
        Set(typeof(Thing), other, "positionInt", new IntVec3(3, 0, 1));
        PlaceFixtureBuilding(other, map);
        Check(!ship.CanDriveIn(obj) && !obj.InterceptionEligible && !obj.BuildThrusters().Any()
            && obj.HasTag(SpaceObjectTag.Shuttle),
            "hull sharing a host keeps its Shuttle class role but cannot drive the host or mark it as a PD target");
        var occupied = new List<IntVec3>();
        SpaceCollision.CollectDebugSurface(obj, occupied, out _, out _);
        Check(occupied.Contains(ship.Anchor.Position) && occupied.Contains(other.Position)
            && occupied.Contains(new IntVec3(4, 0, 4)) && occupied.Count == 3,
            "shared collision surface merges subclass geometry and unowned environmental buildings once");
        RemoveFixtureBuilding(other, map);
        Check(ship.CanDriveIn(obj) && obj.InterceptionEligible && obj.MotionInfo.thrusters.Count() == 2,
            "host removal refreshes driver eligibility and object role and propulsion caches together");

        // Scope is supplied by a hull adapter; the real foundation provider must honor it.
        Map foundationMap = TestMap(1200);
        CompDeltaVPilotConsole console = AddTestConsole(foundationMap, player, 1201);
        var engineDef = TestBuildingDef("engine");
        engineDef.comps.Add(new CompProperties_GravshipThruster());
        var engine = AddTestBuilding(foundationMap, player, 1202, engineDef,
            new CompThrusterPowerLimit { powerPercent = 25 });
        MoveCombatFixture(engine, new IntVec3(2, 0, 2));
        var orphan = AddTestBuilding(foundationMap, player, 1203, engineDef, new EmptyComp());
        MoveCombatFixture(orphan, new IntVec3(4, 0, 0));
        var foundation = new ScopedFoundation(console.Ship) { member = engine };
        var foundationObject = new ProviderObject(1200, foundationMap, obj.pose, foundation);
        universe.objects.Add(foundationObject);
        Current.Game.GetComponent<UniverseManager>().ShipStructure.InvalidateAll();
        Check(!foundationObject.InterceptionEligible && foundationObject.HasTag(SpaceObjectTag.Ship)
            && foundationObject.HasTag(SpaceObjectTag.Foundation)
            && !foundationObject.HasTag(SpaceObjectTag.Shuttle),
            "foundation ships keep the Ship and Foundation roles and are excluded from point-defense targets");
        Check(foundation.Transfer.console == console.parent && foundation.Transfer.body == null
            && foundation.Transfer.ownerId == console.shipId && foundation.Transfer.includeTerrain,
            "foundation transfer provider supplies its console and ownership through the same contract");
        ShipBase cachedFoundation = console.Vessel;
        Check(ReferenceEquals(cachedFoundation, console.Vessel)
            && ReferenceEquals(cachedFoundation, (ShipBase)console.Ship),
            "structural snapshot conversion preserves the common vessel adapter and its caches");
        var installed = foundationObject.MotionInfo.thrusters.ToList();
        Check(installed.Count == 1 && installed[0].thing == engine
            && Math.Abs(installed[0].thrust - ShipPhysics.ThrusterThrust * 0.25f) < 0.01f,
            "foundation provider exposes only its installed thruster and preserves the real power limit");
        var replacementMap = TestMap(1300);
        Ship sourceSnapshot = console.Ship;
        DriveSubject identity = cachedFoundation.Identity;
        ShipStructure structure = cachedFoundation.StructuralState;
        TransferFixtureBuilding((Building)console.parent, replacementMap);
        ShipBase relocated = console.Vessel;
        Check(!sourceSnapshot.IsValid && relocated.IsValid && relocated.Map == replacementMap
            && relocated.Identity.Equals(identity) && ReferenceEquals(relocated, cachedFoundation)
            && ReferenceEquals(relocated.StructuralState, structure) && structure.Map == replacementMap,
            "cross-map transfer invalidates the source snapshot and retains the vessel, identity and structure");
        universe.objects.Clear();
        Find.Maps.Clear();
        ShipRegistry.ClearCaches();
        ShipPhysics.ClearCache();
        SpaceCollision.ClearCaches();
    }
}
