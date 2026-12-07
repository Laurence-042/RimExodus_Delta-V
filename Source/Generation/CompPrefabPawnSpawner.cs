using System.Collections.Generic;
using System;
using System.Linq;
using RimWorld;
using Verse;

namespace DeltaV
{
    public class CompProperties_PrefabPawnSpawner : CompProperties
    {
        public PawnKindDef pawnKind;
        public PawnKindDef fallbackPawnKind;
        public float fallbackRadius = 3f;

        public CompProperties_PrefabPawnSpawner()
        {
            compClass = typeof(CompPrefabPawnSpawner);
        }
    }

    /// <summary>
    /// 一个标记生成一名 pawn。优先原格；只有原格不可站立时才在附近找落点。
    /// 未指定 pawnKind 时先取目标派系基础成员，再走原版派系 PawnKind 池；
    /// 都没有时使用 Def 的后备种类。
    /// </summary>
    public class CompPrefabPawnSpawner : CompPrefabMarker
    {
        public CompProperties_PrefabPawnSpawner Props => (CompProperties_PrefabPawnSpawner)props;
        private PawnKindDef pawnKindOverride;
        private FactionDef factionDef;
        private bool playerFaction, factionless, unarmed;
        private ThingDef weaponDef, weaponStuff;
        internal int leaderThingId;
        internal List<int> childThingIds, peerThingIds, followingAnchorIds;
        internal bool follow, promote, capturedPawn;

        internal void CopyPawn(Pawn pawn)
        {
            capturedPawn = true;
            pawnKindOverride = pawn.kindDef;
            playerFaction = pawn.Faction?.IsPlayer == true;
            factionless = pawn.Faction == null;
            factionDef = playerFaction ? null : pawn.Faction?.def;
            weaponDef = pawn.equipment?.Primary?.def;
            weaponStuff = pawn.equipment?.Primary?.Stuff;
            unarmed = weaponDef == null;
            var ship = pawn.TryGetComp<CompPawnFleetCommand>()?.Vessel;
            follow = ship?.Control.task == PlayerAutoTaskKind.Fleet;
            promote = ship?.FleetCommand.promoteFirstChild == true;
        }

        public override void PostExposeData()
        {
            base.PostExposeData();
            Scribe_Defs.Look(ref pawnKindOverride, "DeltaV_prefabPawnKind");
            Scribe_Defs.Look(ref factionDef, "crewFaction");
            Scribe_Values.Look(ref playerFaction, "crewPlayer");
            Scribe_Values.Look(ref factionless, "crewFactionless");
            Scribe_Defs.Look(ref weaponDef, "crewWeapon");
            Scribe_Defs.Look(ref weaponStuff, "crewWeaponStuff");
            Scribe_Values.Look(ref unarmed, "crewUnarmed");
            Scribe_Values.Look(ref leaderThingId, "crewLeader");
            Scribe_Collections.Look(ref childThingIds, "crewChildren", LookMode.Value);
            Scribe_Collections.Look(ref peerThingIds, "crewPeers", LookMode.Value);
            Scribe_Collections.Look(ref followingAnchorIds, "crewFollowingAnchors", LookMode.Value);
            Scribe_Values.Look(ref capturedPawn, "crewCaptured");
            Scribe_Values.Look(ref follow, "crewFollow");
            Scribe_Values.Look(ref promote, "crewPromote");
        }

        public override IEnumerable<Gizmo> CompGetGizmosExtra()
        {
            if (!DebugSettings.godMode) yield break;
            yield return new Command_Action
            {
                defaultLabel = "DeltaV_ShipPlanCrewKind".Translate() + ": " +
                    (pawnKindOverride?.LabelCap.ToString() ?? "DeltaV_ShipPlanCrewDefault".Translate().ToString()),
                defaultDesc = "DeltaV_ShipPlanCrewKindDesc".Translate(),
                icon = parent.def.uiIcon,
                action = () =>
                {
                    if (!DebugSettings.godMode) return;
                    var choices = new List<FloatMenuOption>
                    {
                        new FloatMenuOption("DeltaV_ShipPlanCrewDefault".Translate(), () =>
                        { if (DebugSettings.godMode) pawnKindOverride = null; })
                    };
                    foreach (var race in DefDatabase<PawnKindDef>.AllDefsListForReading
                        .Where(k => k.race?.race != null).GroupBy(k => k.race).OrderBy(g => g.Key.label))
                    {
                        var kinds = race.OrderBy(k => k.label).ThenBy(k => k.defName).ToList();
                        choices.Add(new FloatMenuOption(race.Key.LabelCap + " (" + race.Key.defName + ")", () =>
                            Find.WindowStack.Add(new FloatMenu(kinds.Select(k =>
                                Option(k.LabelCap + " (" + k.defName + ")", () => pawnKindOverride = k)).ToList()))));
                    }
                    Find.WindowStack.Add(new FloatMenu(choices));
                }
            };
            yield return Menu("DeltaV_CrewFaction", playerFaction ? Faction.OfPlayer.Name : factionless
                ? "DeltaV_CrewNoFaction".Translate().ToString() : factionDef?.LabelCap.ToString(), () =>
            {
                void SetFaction(FactionDef def, bool player = false, bool none = false)
                { factionDef = def; playerFaction = player; factionless = none; }
                var list = new List<FloatMenuOption> {
                    Option("DeltaV_ShipPlanCrewDefault".Translate(), () => SetFaction(null)),
                    Option(Faction.OfPlayer.Name, () => SetFaction(null, player: true)),
                    Option("DeltaV_CrewNoFaction".Translate(), () => SetFaction(null, none: true)) };
                list.AddRange(Find.FactionManager.AllFactions.Where(f => !f.IsPlayer && !f.defeated)
                    .Select(f => f.def).Distinct().OrderBy(d => d.label)
                    .Select(d => Option(d.LabelCap + " (" + d.defName + ")", () => SetFaction(d))));
                return list;
            });
            yield return Menu("DeltaV_CrewWeapon", unarmed ? "DeltaV_CrewUnarmed".Translate().ToString()
                : weaponDef?.LabelCap.ToString(), () =>
            {
                void SetWeapon(ThingDef def, bool none = false) { weaponDef = def; weaponStuff = null; unarmed = none; }
                var list = new List<FloatMenuOption> {
                    Option("DeltaV_ShipPlanCrewDefault".Translate(), () => SetWeapon(null)),
                    Option("DeltaV_CrewUnarmed".Translate(), () => SetWeapon(null, true)) };
                list.AddRange(DefDatabase<ThingDef>.AllDefsListForReading.Where(d => d.IsWeapon && d.equipmentType == EquipmentType.Primary)
                    .OrderBy(d => d.label).Select(d => Option(d.LabelCap + " (" + d.defName + ")", () => SetWeapon(d))));
                return list;
            });
        }

        private static FloatMenuOption Option(string label, Action choose) =>
            new FloatMenuOption(label, () => { if (DebugSettings.godMode) choose(); });

        private Command_Action Menu(string key, string current, Func<List<FloatMenuOption>> choices) =>
            new Command_Action { defaultLabel = key.Translate() + ": " + (current ?? "DeltaV_ShipPlanCrewDefault".Translate().ToString()),
                icon = parent.def.uiIcon, action = () => { if (DebugSettings.godMode) Find.WindowStack.Add(new FloatMenu(choices())); } };

        internal Faction ResolveFaction(Faction host)
        {
            Faction faction = playerFaction ? Faction.OfPlayer : factionless ? null : factionDef == null
                ? host : Find.FactionManager.FirstFactionOfDef(factionDef);
            if (factionDef != null && faction == null)
                throw new InvalidOperationException($"Prefab pawn faction {factionDef.defName} is absent.");
            return faction;
        }

        internal PawnKindDef ResolveKind(Faction faction) => pawnKindOverride ?? Props.pawnKind
                ?? faction?.def.basicMemberKind
                ?? faction?.RandomPawnKind()
                ?? Props.fallbackPawnKind;

        public override void Expand(PrefabSpawnContext context)
        {
            Faction faction = ResolveFaction(context.Faction);
            PawnKindDef kind = ResolveKind(faction);
            if (kind == null)
            {
                Log.Warning($"[DeltaV] Pawn prefab marker at {parent.Position} has no usable PawnKind "
                    + $"(faction={context.Faction?.def.defName ?? "none"}).");
                return;
            }
            IntVec3 spawnCell = IntVec3.Invalid;
            IntVec3 origin = parent.Position;
            foreach (IntVec3 cell in GenRadial.RadialCellsAround(origin, Props.fallbackRadius, useCenter: true))
            {
                if (cell.InBounds(context.Map) && cell.Standable(context.Map)
                    && cell.GetFirstPawn(context.Map) == null
                    && (cell == origin || cell.GetFirstBuilding(context.Map) == null))
                {
                    spawnCell = cell;
                    break;
                }
            }
            if (!spawnCell.IsValid)
            {
                Log.Warning($"[DeltaV] Pawn prefab marker at {parent.Position} has no standable spawn cell.");
                return;
            }
            // Pocket maps have no world tile; use the same tile-free request as
            // procedural ship crew generation.
            Pawn pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(kind, faction, forceGenerateNewPawn:
                capturedPawn || playerFaction || factionless || factionDef != null || weaponDef != null || unarmed));
            SpacePawnEquipment.EnsureVacuumSuit(pawn);
            if (unarmed) pawn.equipment?.Primary?.Destroy();
            else if (weaponDef != null) SpacePawnEquipment.EquipWeapon(pawn, weaponDef, weaponStuff);
            else SpacePawnEquipment.EnsureFactionWeapon(pawn, faction);
            if (GenSpawn.Spawn(pawn, spawnCell, context.Map, WipeMode.Vanish) != pawn || !pawn.Spawned)
            {
                Log.Warning($"[DeltaV] Pawn prefab marker at {parent.Position} failed to spawn {kind.defName} at {spawnCell}.");
                return;
            }
            if (pawn.TryGetComp<CompPawnFleetCommand>() is { } command)
            {
                command.command.promoteFirstChild = promote;
                if (capturedPawn) command.Vessel.Control.End(PlayerAutoTaskKind.Fleet);
                context.PawnExpanded?.Invoke(this, command.Vessel);
            }
            if (!parent.Destroyed)
            {
                parent.Destroy(DestroyMode.Vanish);
            }
        }
    }
}
