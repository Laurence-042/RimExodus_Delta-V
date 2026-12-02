using System;
using System.Collections.Generic;
using System.IO;
using System.Xml;
using HarmonyLib;
using RimWorld;
using Verse;

// Each regression executable owns a fresh game process. Load the Core storage schema
// before creating any devices, so their parent filters come from the native Def tree.
internal static class VanillaGameFixture
{
    internal static ThingDef Cargo { get; private set; }

    internal static void LoadStorageDefs(string gameRoot, Action<bool, string> check)
    {
        string defs = Path.Combine(gameRoot, "Data", "Core", "Defs");
        var scene = new Harmony("DeltaV.Offline.StorageDefs");
        bool profiling = DeepProfiler.enabled;
        try
        {
            // Core-only package discovery and texture creation ordinarily require Unity.
            var skip = new HarmonyMethod(typeof(VanillaGameFixture), nameof(SkipScene));
            scene.Patch(typeof(BaseContent).TypeInitializer, prefix: skip);
            scene.Patch(typeof(ModsConfig).TypeInitializer, prefix: skip);
            scene.Patch(AccessTools.PropertyGetter(typeof(Prefs), nameof(Prefs.LogVerbose)),
                prefix: new HarmonyMethod(typeof(VanillaGameFixture), nameof(QuietProfiler)));
            AccessTools.Field(typeof(ModsConfig), "activeModsHashSet").SetValue(null,
                new HashSet<string> { "ludeon.rimworld" });
            DeepProfiler.enabled = false;
            LoadStorageXml(Path.Combine(defs, "ThingCategoryDefs", "ThingCategories.xml"),
                Path.Combine(defs, "Misc", "SpecialThingFilterDefs", "SpecialThingFilters.xml"));

            Cargo = new ThingDef { defName = "OfflineStorageCargo", label = "cargo",
                category = ThingCategory.Item, thingClass = typeof(ThingWithComps),
                thingCategories = new List<ThingCategoryDef> { DefDatabase<ThingCategoryDef>.GetNamed("ResourcesRaw") },
                stackLimit = 75, useHitPoints = false, passability = Traversability.Standable };
            var projectile = new ThingDef { defName = "OfflineStorageProjectile", label = "projectile",
                category = ThingCategory.Projectile, thingClass = typeof(Projectile_Explosive) };
            DefDatabase<ThingDef>.Add(Cargo);
            DefDatabase<ThingDef>.Add(projectile);
            DirectXmlCrossRefLoader.ResolveAllWantedCrossReferences(FailMode.LogErrors);
            DirectXmlCrossRefLoader.Clear();
            // Limit the binding pass to the two Def families loaded by this fixture.
            scene.Patch(AccessTools.Method(typeof(DefOfHelper), "BindDefsFor"),
                prefix: new HarmonyMethod(typeof(VanillaGameFixture), nameof(IsStorageDefOf)));
            DefOfHelper.RebindAllDefOfs(earlyTryMode: true);
            ThingCategoryNodeDatabase.FinalizeInit();
            foreach (ThingCategoryDef category in DefDatabase<ThingCategoryDef>.AllDefs)
                category.ResolveReferences();
            var shooting = DefDatabase<SpecialThingFilterDef>.GetNamed("AllowBookShooting");
            var skills = DefDatabase<ThingCategoryDef>.GetNamed("SkillGain");
            check(shooting.parentCategory == skills && shooting.allowedByDefault
                && skills.childSpecialFilters.Contains(shooting)
                && DefDatabase<SpecialThingFilterDef>.GetNamedSilentFail("UnnamedDef") == null,
                "native XML inheritance supplies the concrete book filter's category and default");
            var parent = StorageSettings.EverStorableFixedSettings().filter;
            check(ThingCategoryDefOf.Root == DefDatabase<ThingCategoryDef>.GetNamed("Root")
                && SpecialThingFilterDefOf.AllowLargeCorpses == DefDatabase<SpecialThingFilterDef>.GetNamed("AllowLargeCorpses")
                && ThingCategoryDefOf.Root.ContainedInThisOrDescendant(Cargo)
                && Cargo.EverStorable(true) && parent.Allows(Cargo)
                && !projectile.EverStorable(true) && !parent.Allows(projectile),
                "Core category tree and native fixed storage filter admit cargo and exclude projectiles");
        }
        finally
        {
            DeepProfiler.enabled = profiling;
            scene.UnpatchAll(scene.Id);
        }
    }

    private static void LoadStorageXml(params string[] paths)
    {
        var assets = new List<LoadableXmlAsset>();
        XmlInheritance.Clear();
        try
        {
            foreach (string path in paths)
            {
                var asset = new LoadableXmlAsset(path, File.ReadAllText(path));
                // Keep native category PostLoad and tree construction without requesting textures.
                foreach (XmlNode icon in asset.xmlDoc.SelectNodes("/Defs/ThingCategoryDef/iconPath"))
                    icon.ParentNode.RemoveChild(icon);
                assets.Add(asset);
                XmlInheritance.TryRegisterAllFrom(asset, null);
            }
            XmlInheritance.Resolve();
            foreach (var asset in assets)
                foreach (XmlNode node in asset.xmlDoc.DocumentElement.ChildNodes)
                    switch (DirectXmlLoader.DefFromNode(node, asset))
                    {
                        case ThingCategoryDef category: DefDatabase<ThingCategoryDef>.Add(category); break;
                        case SpecialThingFilterDef filter: DefDatabase<SpecialThingFilterDef>.Add(filter); break;
                    }
        }
        finally { XmlInheritance.Clear(); }
    }

    private static bool IsStorageDefOf(Type type) =>
        type == typeof(ThingCategoryDefOf) || type == typeof(SpecialThingFilterDefOf);
    private static bool SkipScene() => false;
    private static bool QuietProfiler(ref bool __result) { __result = false; return false; }
}
