using System.Collections.Generic;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;

namespace DeltaV
{
    /// <summary>武器局部几何的唯一入口。偏移均以朝北 Def 坐标记录，再随 Rot4 旋转。</summary>
    public static class SpaceWeaponGeometry
    {
        public static bool WithinFireDeviation(float targetMapAngle, float muzzleMapAngle,
            float allowedDegrees)
        {
            return Mathf.Abs(Mathf.DeltaAngle(targetMapAngle * Mathf.Rad2Deg,
                muzzleMapAngle * Mathf.Rad2Deg)) <= Mathf.Clamp(allowedDegrees, 0f, 180f) + 0.001f;
        }

        public static IntVec3 RotatedCell(Thing thing, IntVec3 northOffset)
        {
            return thing.Position + northOffset.RotatedBy(thing.Rotation);
        }

        public static Vector2 FootprintCenter(Thing thing)
        {
            CellRect rect = thing.OccupiedRect();
            return new Vector2((rect.minX + rect.maxX + 1) * 0.5f,
                (rect.minZ + rect.maxZ + 1) * 0.5f);
        }

        public static Vector2 MuzzleMapPoint(CompSpaceWeapon weapon)
            => !weapon.WeaponProps.acceleratorStarts.NullOrEmpty() && weapon.Layout.acceleration.muzzleMap is Vector2 exit
                ? exit : MuzzleMapPointAtAngle(weapon, null);

        internal static Vector2 CasematePivotOffset(Thing thing)
            => SpaceTransform.RotatePlacementOffset(thing.def.building?.turretTopOffset ?? Vector2.zero, thing.Rotation);

        internal static Vector2 MuzzleMapPointAtAngle(CompSpaceWeapon weapon, float? turretAngle)
        {
            Vector2 center = FootprintCenter(weapon.parent)
                + SpaceTransform.RotatePlacementOffset(weapon.Mount.Offset, weapon.parent.Rotation);
            if (weapon.WeaponProps.turretMuzzleDistance > 0f
                && weapon.Component<CompSpaceWeaponTraverse>() != null)
            {
                if (!weapon.WeaponProps.topTurret) center += CasematePivotOffset(weapon.parent);
                return center + SpaceTransform.Rotate(Vector2.right, turretAngle ?? weapon.FacingAngle)
                    * weapon.WeaponProps.turretMuzzleDistance;
            }
            Vector2 local = weapon.WeaponProps.muzzleOffset;
            // muzzleOffset 与 IntVec3 槽位同样以朝北 Def 坐标记录；不要混用
            // East=0 的航向角，否则 North 建筑的 +Z 偏移会被错误转到 -X。
            return center + SpaceTransform.RotatePlacementOffset(local, weapon.parent.Rotation);
        }

        public static int OwnerIdOf(Thing thing)
        {
            if (thing?.Map == null) return 0;
            var index = Current.Game?.GetComponent<UniverseManager>()?.ShipStructure;
            return index != null && index.TryFootprintOwner(thing, out int owner)
                ? owner
                : ShipStructureIndex.OwnerOfFootprint(SubstructureOwnership.TryGet(thing.Map), thing.OccupiedRect());
        }
    }

    public class CompProperties_SpaceWeaponTraverse : CompProperties
    {
        public float turnRateDegPerSec = 60f;
        public float fireToleranceDeg = 2f;
        public float mechanicalArcDeg = 360f;

        public CompProperties_SpaceWeaponTraverse()
        {
            compClass = typeof(CompSpaceWeaponTraverse);
        }
    }

    /// <summary>可转炮塔的权威角度。角度采用地图帧弧度，与 SpaceWeapon 的发射方向同口径。</summary>
    public class CompSpaceWeaponTraverse : ThingComp
    {
        private float currentAngle;
        [Unsaved] private float angleAtTickStart;
        [Unsaved] private int rotationTick = -1;
        [Unsaved] private int spaceCommandTick = -1;

        public CompProperties_SpaceWeaponTraverse TraverseProps =>
            (CompProperties_SpaceWeaponTraverse)props;
        public float CurrentAngle => currentAngle;

        public void RotateForPrefab(Rot4 rotation)
        {
            currentAngle = SpaceTransform.WrapAngle(currentAngle
                + ShipOrientation.AngleFromRot4(rotation)
                - ShipOrientation.AngleFromRot4(Rot4.North));
        }

        internal void InitializeFacing() => currentAngle = ShipOrientation.AngleFromRot4(parent.Rotation);

        public override void PostSpawnSetup(bool respawningAfterLoad)
        {
            base.PostSpawnSetup(respawningAfterLoad);
            if (!respawningAfterLoad) InitializeFacing();
            ApplyToVanillaTop();
        }

        public override void PostExposeData()
        {
            base.PostExposeData();
            Scribe_Values.Look(ref currentAngle, "currentAngle", 0f);
        }

        public void AimAt(float mapAngle)
        {
            spaceCommandTick = Find.TickManager.TicksGame;
            AdvanceToward(mapAngle);
        }

        public void AimAtVanilla(float mapAngle)
        {
            if (spaceCommandTick == Find.TickManager.TicksGame) return;
            AdvanceToward(mapAngle);
        }

        public bool AlignedTo(float mapAngle)
        {
            return Mathf.Abs(SpaceTransform.WrapAngle(currentAngle - mapAngle))
                <= TraverseProps.fireToleranceDeg * Mathf.Deg2Rad;
        }

        public static float MapAngleTo(LocalTargetInfo target, Thing turret)
        {
            Vector3 delta = target.Cell.ToVector3Shifted() - turret.DrawPos;
            return Mathf.Atan2(delta.z, delta.x);
        }

        private void AdvanceToward(float mapAngle)
        {
            CompSpaceWeapon weapon = parent.TryGetComp<CompSpaceWeapon>();
            if (weapon != null ? !weapon.Operational
                : parent.TryGetComp<CompPowerTrader>() is { PowerOn: false }
                    || parent.TryGetComp<CompFlickable>() is { SwitchIsOn: false }) return;
            int now = Find.TickManager.TicksGame;
            if (rotationTick != now)
            {
                rotationTick = now;
                angleAtTickStart = currentAngle;
            }
            currentAngle = AngleAfter(angleAtTickStart, mapAngle, 1f / 60f);
            ApplyToVanillaTop();
        }

        internal float AngleAfter(float start, float desired, float seconds)
        {
            float delta = SpaceTransform.WrapAngle(ClampToMechanicalArc(desired) - start);
            float max = TraverseProps.turnRateDegPerSec * Mathf.Deg2Rad * Mathf.Max(0, seconds);
            return start + Mathf.Clamp(delta, -max, max);
        }

        private float ClampToMechanicalArc(float angle)
        {
            float half = TraverseProps.mechanicalArcDeg * 0.5f * Mathf.Deg2Rad;
            if (half >= Mathf.PI - 0.001f) return angle;
            float baseAngle = ShipOrientation.AngleFromRot4(parent.Rotation);
            return baseAngle + Mathf.Clamp(SpaceTransform.WrapAngle(angle - baseAngle), -half, half);
        }

        private void ApplyToVanillaTop()
        {
            if (parent is Building_TurretGun turret)
            {
                // 原版 AngleFlat 以 North=0、顺时针为正；Delta-V 以 East=0、逆时针为正。
                turret.Top.CurRotation = 90f - currentAngle * Mathf.Rad2Deg;
            }
        }
    }

    public class DefModExtension_SpaceMissileAmmo : DefModExtension
    {
        public ThingDef spaceProjectileDef;
    }

    public class CompProperties_SpaceWeaponMagazine : CompProperties
    {
        public bool externalMissileSupply;
        public ThingDef projectileDef;
        public float ammoPerShot = 1f;
        public float unitMass = 1f;
        public int defaultPriority;
        public bool attachment;
        public float armorPenetrationScale = 1f;

        public CompProperties_SpaceWeaponMagazine()
        {
            compClass = typeof(CompSpaceWeaponMagazine);
        }

        public override IEnumerable<string> ConfigErrors(ThingDef parentDef)
        {
            foreach (string error in base.ConfigErrors(parentDef)) yield return error;
            if (ammoPerShot <= 0f || unitMass <= 0f)
                yield return $"{parentDef.defName}: invalid ammunition stock configuration";
        }

        public override IEnumerable<StatDrawEntry> SpecialDisplayStats(StatRequest req)
        {
            yield return SpaceCombatStats.Entry("DeltaV_StatAmmoPerShot",
                (req.Thing?.TryGetComp<CompWeaponTuning>()?.mass ?? ammoPerShot).ToString("0.##"), 5060);
            if (armorPenetrationScale > 1f)
                yield return SpaceCombatStats.Entry("DeltaV_StatArmorPenetrationScale",
                    armorPenetrationScale.ToString("0.##") + "×", 5050);
        }
    }

    /// <summary>通过原版 Refuelable 读取弹头/装药；导弹适配原版可换弹组件。</summary>
    public partial class CompSpaceWeaponMagazine : ThingComp, ISpaceWeaponFireCommit
    {
        private int priority;
        private bool initialized;

        public CompProperties_SpaceWeaponMagazine MagazineProps =>
            (CompProperties_SpaceWeaponMagazine)props;
        internal CompSpaceWeapon HostWeapon => CompSpaceWeapon.ForComponent(this)
            ?? parent.TryGetComp<CompSpaceWeaponAttachment>()?.HostWeapon;
        public CompRefuelable Refuelable => Supply(GunSupplyKind.Heads) ?? parent.TryGetComp<CompRefuelable>();
        public CompChangeableProjectile ChangeableProjectile => parent.TryGetComp<CompChangeableProjectile>();
        internal bool IsMissileChamber => MagazineProps.externalMissileSupply;
        public int Priority => priority;
        public bool HasShot => ChangeableProjectile != null
            ? ChangeableProjectile.Loaded && ChangeableProjectile.Projectile != null
            : Refuelable != null && Refuelable.Fuel + 0.0001f >= MagazineProps.ammoPerShot;
        public ThingDef SelectedProjectileDef => ResolveProjectile(HostWeapon);

        private bool UsesAlternateBallistics(CompSpaceWeapon weapon) => weapon?.WeaponProps.armorPiercingHeadDef is { } head
            && Supply(GunSupplyKind.Heads)?.SelectedHead == head;

        internal ThingDef ResolveProjectile(CompSpaceWeapon weapon) => ChangeableProjectile?.LoadedShell
            ?.GetModExtension<DefModExtension_SpaceMissileAmmo>()?.spaceProjectileDef
            ?? ChangeableProjectile?.Projectile ?? MagazineProps.projectileDef
            ?? (UsesAlternateBallistics(weapon) ? weapon.WeaponProps.armorPiercingProjectileDef : null);

        internal float UnitMass(CompSpaceWeapon weapon) => UsesAlternateBallistics(weapon)
            ? weapon.WeaponProps.armorPiercingUnitMass : MagazineProps.unitMass;

        public void NotifyShotCommitted(SpaceWeaponShot shot) => QueueReload();

        private void EjectLoadedShell()
        {
            CompChangeableProjectile chamber = parent.TryGetComp<CompChangeableProjectile>();
            if (!parent.Spawned || chamber?.Loaded != true) return;
            Thing shell = ThingMaker.MakeThing(chamber.LoadedShell);
            shell.stackCount = chamber.loadedCount;
            if (GenPlace.TryPlaceThing(shell, parent.Position, parent.Map, ThingPlaceMode.Near))
                chamber.LoadShell(null, 0);
            else shell.Destroy(DestroyMode.Vanish);
        }

        internal void QueueReload()
        {
            if (IsMissileChamber && parent.Spawned) Current.Game?.GetComponent<UniverseManager>()?.Weapons.QueueMissileReload(this);
        }

        internal void TryReload()
        {
            if (!parent.Spawned || parent.Map == null || parent.Map.Disposed) return;
            CompChangeableProjectile chamber = parent.TryGetComp<CompChangeableProjectile>();
            if (chamber == null) return;
            if (chamber.Loaded && !chamber.allowedShellsSettings.AllowedToAccept(chamber.LoadedShell))
                EjectLoadedShell();
            if (chamber.Loaded) return;
            CompPowerTrader power = parent.TryGetComp<CompPowerTrader>();
            if (power != null && !power.PowerOn) return;

            foreach (var stock in CompatibleReserve())
            {
                if (!stock.magazine.TryTake(stock.shell)) continue;
                chamber.LoadShell(stock.shell, 1);
                return;
            }
        }

        private IEnumerable<(CompMissileMagazineFacility magazine, ThingDef shell)> CompatibleReserve()
        {
            var chamber = ChangeableProjectile;
            if (!IsMissileChamber || chamber == null || !parent.Spawned
                || SpaceWeaponGeometry.OwnerIdOf(parent) <= 0 || HostWeapon is not CompSpaceWeapon weapon)
                yield break;
            foreach (var stock in CompatibleReserve(weapon.AttachedThings(), chamber, parent.Faction))
                yield return stock;
        }

        internal static IEnumerable<(CompMissileMagazineFacility magazine, ThingDef shell)> CompatibleReserve(
            IEnumerable<ThingWithComps> attachments, CompChangeableProjectile chamber, Faction faction)
        {
            foreach (ThingWithComps plugin in attachments)
            {
                if (plugin.TryGetComp<CompMissileMagazineFacility>() is not CompMissileMagazineFacility magazine
                    || !plugin.Spawned || plugin.Faction != faction) continue;
                foreach (ThingDef shell in magazine.StoredMissiles.ToList())
                {
                    if (chamber.allowedShellsSettings.AllowedToAccept(shell))
                        yield return (magazine, shell);
                }
            }
        }

        public override void PostDestroy(DestroyMode mode, Map previousMap)
        {
            base.PostDestroy(mode, previousMap);
            if (!IsMissileChamber || mode == DestroyMode.Vanish || previousMap == null) return;
            CompChangeableProjectile chamber = parent.TryGetComp<CompChangeableProjectile>();
            if (chamber?.Loaded == true)
                GenPlace.TryPlaceThing(chamber.RemoveShell(), parent.Position, previousMap, ThingPlaceMode.Near);
        }

        internal float PenetrationScale(CompSpaceWeapon weapon) => UsesAlternateBallistics(weapon)
            ? weapon.WeaponProps.armorPiercingPenetrationScale : MagazineProps.armorPenetrationScale;

        public override void PostSpawnSetup(bool respawningAfterLoad)
        {
            base.PostSpawnSetup(respawningAfterLoad);
            if (!initialized)
            {
                priority = MagazineProps.defaultPriority;
                initialized = true;
            }
            QueueReload();
            if (!respawningAfterLoad) ShipControlService.NotifyGunnerChange(parent.Map);
        }

        public override void PostDeSpawn(Map map, DestroyMode mode = DestroyMode.Vanish)
        {
            base.PostDeSpawn(map, mode);
            if (IsMissileChamber) Current.Game?.GetComponent<UniverseManager>()?.Weapons.CancelMissileReload(this);
            ShipControlService.NotifyGunnerChange(map);
        }

        public override void ReceiveCompSignal(string signal)
        {
            base.ReceiveCompSignal(signal);
            if (signal == "PowerTurnedOn" || signal == "PowerTurnedOff") QueueReload();
            if (signal == "Refueled" || signal == "RanOutOfFuel")
            {
                ShipControlService.NotifyGunnerChange(parent.Map);
                NotifySupplyChanged();
            }
        }

        public void ConsumeShot()
        {
            if (ChangeableProjectile != null)
                ChangeableProjectile.Notify_ProjectileLaunched();
            else
                Refuelable?.ConsumeFuel(MagazineProps.ammoPerShot);
        }

        public override void PostExposeData()
        {
            base.PostExposeData();
            Scribe_Values.Look(ref priority, "priority", MagazineProps.defaultPriority);
            Scribe_Values.Look(ref initialized, "priorityInitialized", true);
        }

        public override string CompInspectStringExtra()
        {
            var heads = Supply(GunSupplyKind.Heads);
            if (heads?.SelectedHead == null) return null;
            string load = "DeltaV_MagazineHead".Translate(heads.SelectedHead.LabelCap);
            var weapon = HostWeapon;
            if (weapon == null) return load;
            long shots = AvailableShots(weapon);
            return load + "\n" + "DeltaV_MagazineShotsLeft".Translate(shots);
        }

        public override IEnumerable<Gizmo> CompGetGizmosExtra()
        {
            if (ChangeableProjectile is { } chamber)
            {
                if (IsMissileChamber && parent.Faction == Faction.OfPlayer && parent.Spawned && chamber.Loaded)
                    yield return new Command_BatchSetting<CompSpaceWeaponMagazine>("MissileLauncherEject", this, magazines =>
                    {
                        foreach (CompSpaceWeaponMagazine magazine in magazines) magazine.EjectLoadedShell();
                    })
                    {
                        defaultLabel = "CommandExtractShell".Translate(),
                        defaultDesc = "CommandExtractShellDesc".Translate(),
                        icon = chamber.LoadedShell.uiIcon,
                        iconDrawScale = GenUI.IconDrawScale(chamber.LoadedShell),
                    };
                yield break;
            }
            if (parent.Faction != Faction.OfPlayer && !DebugSettings.godMode) yield break;
            var heads = Supply(GunSupplyKind.Heads);
            if (heads?.AlternateHead != null)
                yield return new Command_BatchSetting<CompSpaceWeaponMagazine>("MagazineHead", this, magazines =>
                {
                    var options = new List<FloatMenuOption>();
                    foreach (ThingDef option in new[] { heads.DefaultHead, heads.AlternateHead })
                    {
                        if (option == null || !System.Array.TrueForAll(magazines,
                            magazine => magazine.Supply(GunSupplyKind.Heads)?.AcceptsHead(option) == true)) continue;
                        options.Add(new FloatMenuOption(option.LabelCap, () =>
                        {
                            foreach (var magazine in magazines) magazine.SwitchHead(option);
                        }));
                    }
                    if (options.Count > 0) Find.WindowStack.Add(new FloatMenu(options));
                })
                {
                    defaultLabel = "DeltaV_MagazineHead".Translate(heads.SelectedHead.LabelCap),
                    defaultDesc = "DeltaV_MagazineHeadTip".Translate(),
                    icon = heads.SelectedHead.uiIcon ?? TexCommand.Install,
                };
            yield return new Command_BatchSetting<CompSpaceWeaponMagazine>("MagazinePriority", this,
                magazines =>
                {
                    var options = new List<FloatMenuOption>();
                    for (int value = -2; value <= 5; value++)
                    {
                        int captured = value;
                        options.Add(new FloatMenuOption(captured.ToString(), () =>
                        {
                            foreach (CompSpaceWeaponMagazine magazine in magazines)
                                if (magazine.parent.Spawned && !magazine.parent.Destroyed)
                                { magazine.priority = captured; magazine.NotifySupplyChanged(); }
                        }));
                    }
                    Find.WindowStack.Add(new FloatMenu(options));
                })
            {
                defaultLabel = "DeltaV_MagazinePriority".Translate(priority),
                defaultDesc = "DeltaV_MagazinePriorityTip".Translate(),
                icon = TexCommand.Install,
            };
        }

        private void SwitchHead(ThingDef head)
        {
            if (!parent.Spawned || parent.Destroyed || parent.Faction != Faction.OfPlayer && !DebugSettings.godMode)
                return;
            if (!Supply(GunSupplyKind.Heads).TrySwitchHead(head))
                Messages.Message("DeltaV_MagazineEjectFailed".Translate(parent.LabelCap), parent,
                    MessageTypeDefOf.RejectInput, historical: false);
            ShipControlService.NotifyGunnerChange(parent.Map);
            NotifySupplyChanged();
        }
    }

    public class CompProperties_SpaceWeaponAttachment : CompProperties
    {
        public bool enabledByDefault = true;
        public bool requiresHostPower;
        public bool external;
        public List<ThingDef> allowedHostDefs = new List<ThingDef>();

        public CompProperties_SpaceWeaponAttachment()
        {
            compClass = typeof(CompSpaceWeaponGenericAttachment);
        }
    }

    public abstract class CompSpaceWeaponAttachment : ThingComp
    {
        private bool enabled;
        private bool initialized;
        internal bool SwitchedOn => initialized ? enabled : AttachmentProps.enabledByDefault;
        public bool Enabled => enabled && Powered;
        public CompProperties_SpaceWeaponAttachment AttachmentProps =>
            (CompProperties_SpaceWeaponAttachment)props;
        public bool CompatibleWith(ThingDef hostDef) =>
            AttachmentProps.allowedHostDefs.NullOrEmpty()
            || AttachmentProps.allowedHostDefs.Contains(hostDef);
        public virtual float AvailableShotEnergy => 0f;
        public virtual CompPowerBattery ShotEnergyBattery => null;
        public virtual bool CanSupplyShotEnergy(float wattDays) => false;
        public virtual void ConsumeShotEnergy(float wattDays) { }
        public virtual int? AimSkillFor(CompSpaceWeapon weapon) => null;
        public virtual float SegmentEnergyReduction => 0f;
        public virtual float ShotIntervalMultiplier => 1f;

        public CompSpaceCargo HostCargo
        {
            get
            {
                if (!parent.Spawned) return null;
                foreach (Thing thing in parent.Position.GetThingList(parent.Map))
                    if (thing.TryGetComp<CompSpaceCargo>() is { } cargo
                        && cargo.AttachmentSlotAt(parent.Position) != null) return cargo;
                return null;
            }
        }

        /// <summary>
        /// 覆盖式挂件不是 edifice；同格 EdificeGrid 中留下的建筑就是宿主。
        /// 这与原版 ThingGrid 允许普通 Thing 覆盖 edifice 的语义一致，不需要放置补丁。
        /// </summary>
        public CompSpaceWeapon HostWeapon
        {
            get
            {
                if (!parent.Spawned || parent.Map == null) return null;
                if (AttachmentProps.external)
                {
                    int owner = SpaceWeaponGeometry.OwnerIdOf(parent);
                    return owner <= 0 ? null : SpaceWeaponAttachmentSlots
                        .ExteriorHosts(parent.def, parent.Position, parent.Rotation, parent.Map)
                        .Where(host => host.Faction == parent.Faction && SpaceWeaponGeometry.OwnerIdOf(host) == owner)
                        .Select(host => host.TryGetComp<CompSpaceWeapon>()).FirstOrDefault(weapon => weapon != null);
                }
                return parent.Position.GetEdifice(parent.Map)?.TryGetComp<CompSpaceWeapon>();
            }
        }

        public CompSpaceRailgun HostRailgun
        {
            get
            {
                if (!parent.Spawned || parent.Map == null) return null;
                foreach (Thing thing in parent.Map.thingGrid.ThingsListAtFast(parent.Position))
                {
                    if (thing == parent || thing is not ThingWithComps host || thing.Destroyed) continue;
                    CompSpaceRailgun rail = host.TryGetComp<CompSpaceRailgun>();
                    if (rail != null && rail.AttachmentSlotAt(parent.Position) != null) return rail;
                }
                return null;
            }
        }

        public bool Powered
        {
            get
            {
                if (!AttachmentProps.requiresHostPower) return true;
                ThingWithComps host = HostWeapon?.parent ?? HostRailgun?.parent ?? HostCargo?.parent;
                if (host == null) return false;
                return host.TryGetComp<CompPowerTrader>()?.PowerOn ?? true;
            }
        }

        public override void PostSpawnSetup(bool respawningAfterLoad)
        {
            base.PostSpawnSetup(respawningAfterLoad);
            if (!initialized)
            {
                enabled = AttachmentProps.enabledByDefault;
                initialized = true;
            }
            parent.TryGetComp<CompSwitchableBattery>()?.RefreshConnection();
            if (!respawningAfterLoad) ShipControlService.NotifyGunnerChange(parent.Map);
        }

        public override void PostDeSpawn(Map map, DestroyMode mode = DestroyMode.Vanish)
        {
            base.PostDeSpawn(map, mode);
            ShipControlService.NotifyGunnerChange(map);
        }

        public override void PostExposeData()
        {
            base.PostExposeData();
            Scribe_Values.Look(ref enabled, "enabled", true);
            Scribe_Values.Look(ref initialized, "enabledInitialized", true);
        }

        public override IEnumerable<Gizmo> CompGetGizmosExtra()
        {
            if (parent.Faction != Faction.OfPlayer && !DebugSettings.godMode) yield break;
            yield return new Command_BatchToggle<CompSpaceWeaponAttachment>("AttachmentEnabled",
                this, attachment => attachment.enabled, (attachment, active) =>
                {
                    using var changes = Current.Game?.GetComponent<UniverseManager>()?.ShipStructure.BeginChanges();
                    bool previous = attachment.enabled;
                    attachment.enabled = active;
                    Current.Game?.GetComponent<UniverseManager>()?.ShipStructure.RecordLoadout(
                        attachment.parent, previous, active);
                    attachment.parent.TryGetComp<CompSwitchableBattery>()?.RefreshConnection();
                    attachment.parent.TryGetComp<CompCargoTemperature>()?.RefreshPower();
                    attachment.HostWeapon?.NotifyParametersChanged();
                    ShipControlService.NotifyGunnerChange(attachment.parent.Map);
                })
            {
                defaultLabel = "DeltaV_AttachmentEnabled".Translate(),
                defaultDesc = "DeltaV_AttachmentEnabledTip".Translate(),
                icon = TexCommand.ForbidOff,
            };
        }
    }

    public class CompSpaceWeaponGenericAttachment : CompSpaceWeaponAttachment { }
}
