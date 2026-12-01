using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Verse;

namespace DeltaV
{
    /// <summary>
    /// Shared catalog contract for user-exported and bundled Delta-V resources. User files
    /// override bundled files at the same normalized relative path.
    /// </summary>
    internal sealed class DeltaVResourceCatalog
    {
        private readonly string resourceName;
        private readonly string searchPattern;

        internal string UserDirectory { get; }
        internal string BundledDirectory { get; }
        internal IEnumerable<string> Directories => new[] { UserDirectory, BundledDirectory };

        internal static string ModRootDirectory => LoadedModManager.GetMod<DeltaVMod>()?.Content?.RootDir
            ?? throw new InvalidOperationException("Delta-V content pack is not loaded.");

        internal DeltaVResourceCatalog(string resourceName, string userSubdirectory,
            string bundledSubdirectory, string searchPattern = "*.xml")
        {
            this.resourceName = resourceName;
            this.searchPattern = searchPattern;
            UserDirectory = Path.Combine(GenFilePaths.SaveDataFolderPath, "DeltaV", userSubdirectory);
            BundledDirectory = Path.Combine(ModRootDirectory, "Common", bundledSubdirectory);
        }

        internal List<string> ListFiles() => ListFiles(Directories, searchPattern);

        internal string Resolve(string relativePath)
        {
            foreach (string directory in Directories)
            {
                string path = ResolveWithin(directory, relativePath, resourceName);
                if (File.Exists(path)) return path;
            }
            throw new FileNotFoundException($"{resourceName} '{relativePath}' is missing from the catalog.");
        }

        internal string ExportPath(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName)) throw new ArgumentException("File name is empty.");
            string clean = new string(fileName.Where(character =>
                !Path.GetInvalidFileNameChars().Contains(character)).ToArray()).Trim();
            if (clean.Length == 0) throw new ArgumentException("File name contains no valid characters.");
            if (!clean.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) clean += ".xml";
            Directory.CreateDirectory(UserDirectory);
            return ResolveWithin(UserDirectory, clean, resourceName);
        }

        internal static List<string> ListFiles(IEnumerable<string> directories,
            string searchPattern = "*.xml")
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string directory in directories ?? Enumerable.Empty<string>())
            {
                DirectoryInfo info = new DirectoryInfo(directory);
                if (!info.Exists) continue;
                string root = info.FullName.TrimEnd(Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                foreach (FileInfo file in info.GetFiles(searchPattern, SearchOption.AllDirectories))
                    result.Add(file.FullName.Substring(root.Length).Replace('\\', '/'));
            }
            return result.OrderBy(path => path, StringComparer.Ordinal).ToList();
        }

        internal static string Resolve(IEnumerable<string> directories, string relativePath,
            string resourceName)
        {
            foreach (string directory in directories ?? Enumerable.Empty<string>())
            {
                string path = ResolveWithin(directory, relativePath, resourceName);
                if (File.Exists(path)) return path;
            }
            throw new FileNotFoundException($"{resourceName} '{relativePath}' is missing from the catalog.");
        }

        internal static string ResolveWithin(string directory, string relativePath,
            string resourceName = "resource")
        {
            if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
                throw new ArgumentException($"{resourceName} relative path is empty or rooted.");
            string root = Path.GetFullPath(directory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(Path.Combine(root, relativePath));
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"{resourceName} relative path escapes its catalog: {relativePath}");
            return full;
        }
    }
}
