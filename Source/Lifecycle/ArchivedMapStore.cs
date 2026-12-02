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
            internal readonly List<FleetMemberLink> members;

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
                var members = new List<FleetMemberLink>();
                foreach (XmlElement link in thing.SelectNodes("fleetCommand/members/li"))
                {
                    int key = XmlConvert.ToInt32(link["subjectKey"].InnerText);
                    var kind = (DriveSubjectKind)Enum.Parse(typeof(DriveSubjectKind),
                        link["subjectKind"]?.InnerText ?? nameof(DriveSubjectKind.Foundation));
                    int revision = XmlConvert.ToInt32(link["revision"]?.InnerText ?? "1");
                    members.Add(new FleetMemberLink(new DriveSubject(0, key, kind), revision));
                }
                var summary = archive.globe?.ships?.FirstOrDefault(s => s.Identity == subject);
                string label = summary?.label ?? thing["name"]?["nick"]?.InnerText ?? thing["id"].InnerText;
                anchors.Add(subject, new FleetAnchor(subject, faction, label, members));
            }
            return anchors;
        }

        internal static bool ReplaceMembers(ArchivedSpaceObject archive, DriveSubject parent, List<FleetMemberLink> members)
        {
            try
            {
                string updated = RimExodus.Maps.MapArchive.UpdatePayload(archive.mapData, document =>
                {
                    var thing = FleetThings(document).Single(entry => entry.subject == parent).thing;
                    XmlElement Element(XmlElement owner, string name) =>
                        owner[name] ?? (XmlElement)owner.AppendChild(document.CreateElement(name));
                    var command = Element(thing, "fleetCommand");
                    command.RemoveAttribute("IsNull");
                    var revision = Element(command, "revision");
                    int previous = int.TryParse(revision.InnerText, out int value) ? value : 1;
                    revision.InnerText = XmlConvert.ToString(previous == int.MaxValue ? 1 : previous + 1);
                    var links = Element(command, "members");
                    links.RemoveAll();
                    foreach (var member in members)
                    {
                        var item = (XmlElement)links.AppendChild(document.CreateElement("li"));
                        Element(item, "subjectKey").InnerText = XmlConvert.ToString(member.subjectKey);
                        Element(item, "subjectKind").InnerText = member.subjectKind.ToString();
                        Element(item, "revision").InnerText = XmlConvert.ToString(member.revision);
                    }
                });
                archive.mapData = updated;
                var cached = archive.FleetAnchors[parent].members;
                cached.Clear();
                cached.AddRange(members);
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
