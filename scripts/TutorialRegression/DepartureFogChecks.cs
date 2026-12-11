using System;
using System.Collections.Generic;
using System.Linq;
using DeltaV;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

internal static partial class Program
{
    sealed class DepartureFogBoundary : Exception { }

    sealed class DepartureFogProbe : Thing
    {
        public Action beforeRemoval;
        public int revealed;
        public override void Notify_Unfogged() { revealed++; }
        public override void PreSwapMap()
        {
            beforeRemoval();
            // Stop at the real removal boundary: terrain, power and rendering teardown
            // are outside this fixture. StripDomain and FogGrid are not patched.
            throw new DepartureFogBoundary();
        }
    }

    static void DepartureFogChecks(Game game)
    {
        var map = Raw<Map>(); map.info = new MapInfo { Size = new IntVec3(8, 1, 8) };
        game.Maps.Add(map);
        map.cellIndices = new CellIndices(map);
        map.thingGrid = new ThingGrid(map);
        map.events = new MapEvents(map);
        map.fogGrid = new FogGrid(map);
        AccessTools.Field(typeof(DefOfHelper), "bindingNow").SetValue(null, true);
        var oldMine = DesignationDefOf.Mine;
        DesignationDefOf.Mine = new DesignationDef { defName = "DepartureFogMine", targetType = TargetType.Cell };
        AccessTools.Field(typeof(DefOfHelper), "bindingNow").SetValue(null, false);
        DefDatabase<DesignationDef>.Add(DesignationDefOf.Mine);
        map.designationManager = new DesignationManager(map);
        var oldState = Current.ProgramState;
        Current.ProgramState = ProgramState.MapInitializing;
        var cells = new HashSet<IntVec3> { new IntVec3(2, 0, 2), new IntVec3(3, 0, 2), new IntVec3(2, 0, 3) };
        var probe = new DepartureFogProbe { def = PilotFixtureDef("DepartureFogProbe"), thingIDNumber = 91001 };
        Set(probe, "positionInt", new IntVec3(2, 0, 2));
        Set(probe, "mapIndexOrState", (sbyte)0);
        map.thingGrid.Register(probe);
        var ship = Raw<Gravship>();
        Set(ship, "things", new Dictionary<Thing, PositionData> { [probe] = new PositionData(IntVec3.Zero, Rot4.North) });
        var revealed = new HashSet<IntVec3>();
        map.events.CellFogChanged += (cell, fogged) => { if (!fogged) revealed.Add(cell); };
        try
        {
            foreach (bool terrain in new[] { true, false })
            foreach (int turn in new[] { 0, 1, 2, 3 })
            {
                map.fogGrid.Refog(new CellRect(0, 0, 8, 8));
                revealed.Clear(); probe.revealed = 0;
                Set(ship, "rotation", new Rot4(turn));
                // Invalid/empty requests never reach removal and must not reveal cells.
                GravshipInterop.StripDomain(null, map, cells, terrain);
                GravshipInterop.StripDomain(ship, map, new HashSet<IntVec3>(), terrain);
                Check(map.AllCells.All(map.fogGrid.IsFogged) && revealed.Count == 0,
                    "unexecuted departure preserves source fog");
                bool reached = false;
                probe.beforeRemoval = () =>
                {
                    reached = true;
                    Check(cells.All(c => map.fogGrid.IsFogged(c) == !terrain),
                        "source domain fog is correct before the first PreSwapMap");
                    Check(map.AllCells.Where(c => !cells.Contains(c)).All(map.fogGrid.IsFogged),
                        "domain holes and surrounding cells retain fog for every ship rotation");
                    Check(terrain ? revealed.SetEquals(cells) : revealed.Count == 0,
                        "native fog events match only the departing terrain domain");
                    Check(probe.revealed == (terrain ? 1 : 0),
                        "native Unfog notifies the still-present source entity");
                };
                try { GravshipInterop.StripDomain(ship, map, cells, terrain); }
                catch (DepartureFogBoundary) { }
                Check(reached, "production StripDomain reaches the removal boundary");
            }
        }
        finally
        {
            map.fogGrid.Dispose();
            Current.ProgramState = oldState;
            DesignationDefOf.Mine = oldMine;
            game.Maps.Remove(map);
        }
    }
}
