using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Serialization;
using System.Xml;
using System.Xml.Linq;
using RimWorld;
using UnityEngine;
using Verse;

namespace DeltaV
{
    public sealed class CompProperties_ShipCombatAI : CompProperties
    {
        public CompProperties_ShipCombatAI() { compClass = typeof(CompShipCombatAI); }
    }

    /// <summary>Resolves a ship for the combat strategy editor; backup consoles edit the same ship.</summary>
    public sealed class CompShipCombatAI : ThingComp
    {
        internal ShipBase Vessel
        {
            get
            {
                if (parent?.TryGetComp<CompSpaceShuttle>() is { } hull) return hull.Vessel;
                if (parent?.TryGetComp<CompDeltaVPilotConsole>() is not { } console) return ShipBase.Invalid;
                return console.isMain ? console.Vessel :
                    ShipRegistry.MainConsoleForOwner(parent.Map, console.shipId)?.Vessel ?? ShipBase.Invalid;
            }
        }

        public override IEnumerable<Gizmo> CompGetGizmosExtra()
        {
            if (!CanEdit) yield break;
            if (parent.TryGetComp<CompDeltaVPilotConsole>() == null
                && parent.TryGetComp<CompSpaceShuttle>() == null) yield break;
            yield return new Command_BatchSetting<CompShipCombatAI>("CombatStrategy", this,
                selected => Find.WindowStack.Add(new Dialog_CombatStrategy(selected.Select(comp => comp.Vessel).ToArray())))
            {
                defaultLabel = "DeltaV_CombatAIEdit".Translate(),
                defaultDesc = "DeltaV_CombatAIEditTip".Translate(),
                icon = TexCommand.Install
            };
        }

        internal bool CanEdit => Vessel?.IsValid == true && parent.Spawned && !parent.Destroyed
            && (DebugSettings.godMode || parent.Faction == Faction.OfPlayer);
    }

    internal static class CombatStrategyFile
    {
        private static readonly XmlSerializer Serializer = new XmlSerializer(typeof(CombatStrategy));
        internal static string DirectoryPath => Path.Combine(MapPrefab.ModRootDirectory, "CombatStrategies");

        internal static List<string> Files()
        {
            if (!Directory.Exists(DirectoryPath)) return new List<string>();
            return Directory.GetFiles(DirectoryPath, "*.xml", SearchOption.TopDirectoryOnly)
                .OrderBy(Path.GetFileName, StringComparer.Ordinal).ToList();
        }

        internal static string Export(CombatStrategy strategy)
        {
            strategy.Validate();
            Directory.CreateDirectory(DirectoryPath);
            string stem = new string((strategy.name ?? "Strategy")
                .Where(c => !Path.GetInvalidFileNameChars().Contains(c)).ToArray()).Trim();
            if (stem.Length == 0) stem = "Strategy";
            if (stem.Length > 60) stem = stem.Substring(0, 60);
            string path = Path.Combine(DirectoryPath,
                stem + "_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff") + ".xml");
            using (FileStream stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
                Serializer.Serialize(stream, strategy.Copy());
            return path;
        }

        internal static CombatStrategy Import(string path) => ImportFrom(DirectoryPath, path);

        internal static CombatStrategy ImportFrom(string directory, string path)
        {
            string root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(path);
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Strategy path escapes CombatStrategies.");
            if (new FileInfo(full).Length > 1024 * 1024)
                throw new InvalidDataException("Strategy file is too large.");
            using (FileStream stream = File.OpenRead(full))
            using (XmlReader reader = XmlReader.Create(stream, new XmlReaderSettings
                { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
            {
                var document = XDocument.Load(reader);
                if (document.Root?.Element("format")?.Value != CombatStrategy.CurrentFormat.ToString())
                    throw new InvalidDataException("Unsupported or missing strategy format; expected " + CombatStrategy.CurrentFormat + ".");
                using var parsed = document.CreateReader();
                var strategy = (CombatStrategy)Serializer.Deserialize(parsed);
                strategy.Validate();
                return strategy.Copy();
            }
        }
    }
}
