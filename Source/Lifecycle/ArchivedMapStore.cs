using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace DeltaV
{
    /// <summary>Delta-V performance scopes around REF whole-map archives.</summary>
    internal static class ArchivedMapStore
    {
        internal sealed class FleetAnchor
        {
            internal readonly FleetSubjectFacts facts;
            internal List<FleetMemberLink> members;

            internal FleetAnchor(DriveSubject subject, Faction faction, string label, List<FleetMemberLink> members)
            {
                facts = new FleetSubjectFacts(subject, FleetSubjectRepresentation.Archived, faction, label);
                this.members = members;
            }
        }

        internal static Dictionary<DriveSubject, FleetAnchor> CaptureFleet(Map map) =>
            ShipRegistry.AllLiveShips.Where(s => s.IsValid && s.Map == map)
                .ToDictionary(s => s.Identity, s => new FleetAnchor(s.Identity, s.Faction, s.Label,
                    s.FleetCommand.members?.Select(m => new FleetMemberLink(m.Subject, m.revision)).ToList()
                    ?? new List<FleetMemberLink>()));

        private static IEnumerable<(DriveSubject subject, XmlElement thing)> FleetThings(XmlDocument document)
        {
            foreach (XmlElement thing in document.SelectNodes("/archivedMap/map/things//*[def and id]"))
            {
                string defName = thing["def"].InnerText;
                ThingDef def = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
                if (bool.TryParse(thing["isMain"]?.InnerText, out bool main) && main
                    && int.TryParse(thing["shipId"]?.InnerText, out int owner))
                    yield return (new DriveSubject(0, owner), thing);
                else if (def?.GetCompProperties<CompProperties_SpaceShuttle>() != null)
                    yield return (new DriveSubject(0, Thing.IDNumberFromThingID(thing["id"].InnerText), true), thing);
                else if (def?.GetCompProperties<CompProperties_PawnFleetCommand>() != null
                    && thing["healthTracker"]?["healthState"]?.InnerText != "Dead")
                    yield return (new DriveSubject(0, Thing.IDNumberFromThingID(thing["id"].InnerText),
                        DriveSubjectKind.Personnel), thing);
            }
        }

        internal static Dictionary<DriveSubject, FleetAnchor> ReadFleet(ArchivedSpaceObject archive)
        {
            var anchors = new Dictionary<DriveSubject, FleetAnchor>();
            var factions = Find.FactionManager.AllFactions.ToDictionary(f => f.GetUniqueLoadID());
            foreach (var (subject, thing) in FleetThings(RimExodus.Maps.MapArchive.ReadPayload(archive.mapData)))
            {
                factions.TryGetValue(thing["faction"]?.InnerText ?? "", out var faction);
                var summary = archive.globe?.ships?.FirstOrDefault(s => s.Identity == subject);
                string label = summary?.label ?? thing["name"]?["nick"]?.InnerText ?? thing["id"].InnerText;
                anchors.Add(subject, new FleetAnchor(subject, faction, label, ReadMembers(thing["fleetCommand"])));
            }
            return anchors;
        }

        private static List<FleetMemberLink> ReadMembers(XmlElement command) =>
            command?.SelectNodes("members/li").Cast<XmlNode>().Select(node => new FleetMemberLink(node)).ToList()
            ?? new List<FleetMemberLink>();

        internal static bool EditMembers(ArchivedSpaceObject archive, DriveSubject parent, Action<FleetCommandState> edit)
        {
            try
            {
                List<FleetMemberLink> saved = null;
                archive.mapData = RimExodus.Maps.MapArchive.UpdatePayload(archive.mapData, document =>
                {
                    var thing = FleetThings(document).Single(entry => entry.subject == parent).thing;
                    XmlElement Element(XmlElement owner, string name) =>
                        owner[name] ?? (XmlElement)owner.AppendChild(document.CreateElement(name));
                    var command = Element(thing, "fleetCommand");
                    var revision = Element(command, "revision");
                    var state = new FleetCommandState { members = ReadMembers(command),
                        promoteFirstChild = bool.TryParse(command["promoteFirstChild"]?.InnerText, out bool promote) && promote };
                    if (revision.HasChildNodes) state.revision = XmlConvert.ToInt32(revision.InnerText);
                    edit(state);
                    command.RemoveAttribute("IsNull");
                    revision.InnerText = XmlConvert.ToString(state.revision);
                    if (state.promoteFirstChild)
                        Element(command, "promoteFirstChild").InnerText = "true";
                    else if (command["promoteFirstChild"] is XmlElement succession)
                        command.RemoveChild(succession);
                    var links = Element(command, "members");
                    links.RemoveAll();
                    using var writer = links.CreateNavigator().AppendChild();
                    foreach (var member in state.members)
                    {
                        writer.WriteStartElement("li");
                        member.Write(writer);
                        writer.WriteEndElement();
                    }
                    saved = state.members;
                });
                if (archive.fleetAnchors?.TryGetValue(parent, out var cached) == true) cached.members = saved;
                return true;
            }
            catch (Exception ex)
            {
                Log.Error($"[DeltaV] Could not update archived fleet parent {parent}: {ex}");
                return false;
            }
        }

        public static bool TryCapture(Map map, out string data)
        {
            using var timing = Current.Game?.GetComponent<UniverseManager>()?.Performance.Measure(PerformanceStage.ArchiveCapture) ?? default;
            return RimExodus.Maps.MapPrefabs.CaptureWholeMap(map, out data);
        }
        public static bool CanUnloadLosslessly(Map map) => RimExodus.Maps.MapArchive.CanUnloadLosslessly(map);
        public static bool TryUnload(Map map, bool preserveExternalEvents = true)
            => RimExodus.Maps.MapArchive.TryUnload(map, preserveExternalEvents);
        public static bool TryRestore(string data, int expectedMapId, MapParent expectedParent, out Map map)
        {
            using var timing = Current.Game?.GetComponent<UniverseManager>()?.Performance.Measure(PerformanceStage.ArchiveRestore) ?? default;
            return RimExodus.Maps.MapPrefabs.RestoreWholeMap(data, expectedMapId, expectedParent, out map,
                ArchivedSpaceObject.TolerateUnspawned);
        }
    }
}
