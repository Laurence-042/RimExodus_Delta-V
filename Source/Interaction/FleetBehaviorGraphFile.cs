using System;
using System.Collections.Generic;
using System.IO;
using Verse;

namespace DeltaV
{
    public sealed class FleetBehaviorGraphDocument : IExposable
    {
        public const int CurrentVersion = 1;
        public int version = CurrentVersion;
        public string displayName;
        public FleetBehaviorGraph graph;

        public string DisplayName
        {
            get
            {
                if (displayName.NullOrEmpty()) return graph?.State(graph.InitialStateId)?.DisplayName ?? "-";
                return LanguageDatabase.activeLanguage != null && displayName.CanTranslate()
                    ? displayName.Translate().ToString() : displayName;
            }
        }

        public void ExposeData()
        {
            Scribe_Values.Look(ref version, "version", CurrentVersion);
            Scribe_Values.Look(ref displayName, "displayName");
            Scribe_Deep.Look(ref graph, "graph");
        }
    }

    internal static class FleetBehaviorGraphFile
    {
        private static DeltaVResourceCatalog Catalog =>
            new DeltaVResourceCatalog("Fleet behavior graph", "FleetBehaviors", "FleetBehaviors");

        internal static string UserDirectory => Catalog.UserDirectory;
        internal static List<string> ListFiles() => Catalog.ListFiles();

        internal static FleetBehaviorGraphDocument LoadRelative(string relativePath) =>
            Load(Catalog.Resolve(relativePath));

        internal static string Export(FleetBehaviorGraph graph, string displayName)
        {
            var document = new FleetBehaviorGraphDocument
            {
                displayName = displayName,
                graph = graph?.Clone()
            };
            string stem = displayName.NullOrEmpty() ? "FleetBehavior" : displayName;
            string path = Catalog.ExportPath($"{stem}_{DateTime.Now:yyyyMMdd_HHmmss}");
            return ExportFileService.Write("fleet behavior graph", path,
                target => Save(target, document));
        }

        internal static string Copy(FleetBehaviorGraph graph, string displayName)
        {
            var document = new FleetBehaviorGraphDocument
            {
                displayName = displayName,
                graph = graph?.Clone()
            };
            string path = TemporaryPath();
            try
            {
                Save(path, document);
                return File.ReadAllText(path);
            }
            finally { DeleteTemporary(path); }
        }

        internal static FleetBehaviorGraphDocument Paste(string xml)
        {
            if (xml.NullOrEmpty()) throw new InvalidDataException("Fleet behavior clipboard is empty.");
            string path = TemporaryPath();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, xml);
                return Load(path);
            }
            finally { DeleteTemporary(path); }
        }

        internal static FleetBehaviorGraphDocument Load(string path)
        {
            FleetBehaviorGraphDocument document = null;
            try
            {
                Scribe.loader.InitLoading(path);
                Scribe_Deep.Look(ref document, "document");
                Scribe.loader.FinalizeLoading();
            }
            catch
            {
                Scribe.ForceStop();
                throw;
            }
            if (document?.graph == null)
                throw new InvalidDataException("Fleet behavior document does not contain a graph.");
            if (document.version <= 0 || document.version > FleetBehaviorGraphDocument.CurrentVersion)
                throw new InvalidDataException($"Unsupported fleet behavior document version {document.version}.");
            return document;
        }

        private static void Save(string path, FleetBehaviorGraphDocument document)
        {
            try
            {
                string directory = Path.GetDirectoryName(path);
                if (!directory.NullOrEmpty()) Directory.CreateDirectory(directory);
                Scribe.saver.InitSaving(path, "DeltaVFleetBehavior");
                Scribe_Deep.Look(ref document, "document");
                Scribe.saver.FinalizeSaving();
            }
            catch
            {
                Scribe.ForceStop();
                throw;
            }
        }

        private static string TemporaryPath() => Path.Combine(Path.GetTempPath(),
            "DeltaV", $"FleetBehavior_{Guid.NewGuid():N}.xml");

        private static void DeleteTemporary(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception ex)
            {
                if (DeltaVLog.Enabled(DeltaVLogModule.Development))
                    Log.Warning($"[DeltaV:Development] temporary fleet behavior cleanup failed: {ex.Message}");
            }
        }
    }
}
