using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml.Serialization;

namespace SdvXmlGen
{
    internal static class Program
    {
        public static int Main(string[] args)
        {
            if (args.Length < 2)
            {
                Console.Error.WriteLine("Usage: SdvXmlGen <patched-game-dir> <output-cs>");
                return 1;
            }

            string gameDir = Path.GetFullPath(args[0]);
            string outCs = Path.GetFullPath(args[1]);
            string outDir = Path.GetDirectoryName(outCs);
            if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);

            AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
            {
                string name = new AssemblyName(e.Name).Name + ".dll";
                string candidate = Path.Combine(gameDir, name);
                return File.Exists(candidate) ? Assembly.LoadFrom(candidate) : null;
            };

            Assembly sdv = Assembly.LoadFrom(Path.Combine(gameDir, "Stardew Valley.dll"));
            Type T(string fullName) => sdv.GetType(fullName, throwOnError: true);

            Type tSaveGame = T("StardewValley.SaveGame");
            Type tCharacter = T("StardewValley.Character");
            Type tLocation = T("StardewValley.GameLocation");
            Type tItem = T("StardewValley.Item");
            Type tQuest = T("StardewValley.Quests.Quest");
            Type tTerrain = T("StardewValley.TerrainFeatures.TerrainFeature");
            Type tFarmer = T("StardewValley.Farmer");
            Type tDesc = T("StardewValley.Quests.DescriptionElement");
            Type tLegacyDesc = T("StardewValley.SaveMigrations.SaveMigrator_1_6+LegacyDescriptionElement");

            XmlTypeMapping MakeMap(Type root, params Type[] extras)
            {
                var imp = new XmlReflectionImporter();
                foreach (var e in extras) imp.IncludeType(e);
                return imp.ImportTypeMapping(root);
            }

            Type[] types = new[] { tSaveGame, tFarmer, tLocation, tDesc, tLegacyDesc };
            XmlMapping[] maps = new XmlMapping[]
            {
                MakeMap(tSaveGame, tCharacter, tLocation, tItem, tQuest, tTerrain),
                MakeMap(tFarmer, tItem),
                MakeMap(tLocation, tCharacter, tItem, tTerrain),
                MakeMap(tDesc, tCharacter, tItem),
                MakeMap(tLegacyDesc, tDesc, tCharacter, tItem),
            };

            var genMethod = typeof(XmlSerializer)
                .GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
                .FirstOrDefault(m => m.Name == "GenerateSerializer" && m.GetParameters().Length == 3
                                  && m.GetParameters()[2].ParameterType == typeof(Stream));

            if (genMethod == null)
            {
                Console.Error.WriteLine("ERROR: XmlSerializer.GenerateSerializer(Type[], XmlMapping[], Stream) not found!");
                return 2;
            }

            using (var fs = File.Create(outCs))
            {
                object ok = genMethod.Invoke(null, new object[] { types, maps, fs });
                Console.WriteLine($"GenerateSerializer returned: {ok}");
            }

            var fi = new FileInfo(outCs);
            Console.WriteLine($"Generated C#: {outCs} ({fi.Length / 1024.0:F1} KB)");
            return 0;
        }
    }
}
