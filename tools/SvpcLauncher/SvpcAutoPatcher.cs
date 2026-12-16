using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace SvpcNxLauncher
{
    internal static class SvpcAutoPatcher
    {
        private const string PatchVersion = "SVPC-AUTOPATCH-1.0.0";

        public static void EnsurePatched(string baseDir)
        {
            string intDir    = Path.Combine(baseDir, "smapi-internal");
            string sdvPath   = Path.Combine(baseDir, "Stardew Valley.dll");
            string smapiPath = Path.Combine(baseDir, "StardewModdingAPI.dll");
            string tkPath    = Path.Combine(intDir, "SMAPI.Toolkit.dll");
            string bridgeDll = Path.Combine(baseDir, "SVPC-NX.SmapiBridge.dll");
            string stampPath = Path.Combine(baseDir, ".svpc_patch_stamp.txt");

            // Ensure config.user.json exists with safe Switch defaults
            string cfgUserPath = Path.Combine(intDir, "config.user.json");
            if (!File.Exists(cfgUserPath))
            {
                string cfgUser = "{\n  \"CheckForUpdates\": false,\n  \"ListenForConsoleInput\": false,\n  \"UseCaseInsensitivePaths\": false,\n  \"RewriteMods\": false\n}\n";
                File.WriteAllText(cfgUserPath, cfgUser);
                Program.Log("[AutoPatch] Created smapi-internal/config.user.json");
            }

            string currentSig = ComputeSignature(sdvPath, smapiPath, tkPath);
            if (File.Exists(stampPath))
            {
                try
                {
                    if (File.ReadAllText(stampPath).Trim() == currentSig)
                    {
                        Program.Log("[AutoPatch] Stamp OK -> skipping patch (0ms).");
                        return;
                    }
                }
                catch { }
            }

            if (!File.Exists(bridgeDll))
            {
                Program.Log("[AutoPatch] [ERROR] SVPC-NX.SmapiBridge.dll missing! Cannot auto-patch.");
                return;
            }

            Program.Log("[AutoPatch] Checking/patching PC DLLs on Switch...");
            var resolver = new DefaultAssemblyResolver();
            resolver.AddSearchDirectory(baseDir);
            resolver.AddSearchDirectory(intDir);
            resolver.AddSearchDirectory("/mono/framework_net9.0");

            PatchStardewValley(sdvPath, resolver);

            using (var bridgeAsm = AssemblyDefinition.ReadAssembly(bridgeDll, new ReaderParameters { AssemblyResolver = resolver }))
            {
                PatchSmapiToolkit(tkPath, bridgeAsm, resolver);
                PatchSmapi(smapiPath, bridgeAsm, resolver);
            }

            string newSig = ComputeSignature(sdvPath, smapiPath, tkPath);
            try { File.WriteAllText(stampPath, newSig); } catch { }
            Program.Log("[AutoPatch] Complete & stamped.");
        }

        private static void SafeReplace(string tmp, string dst)
        {
            string bak = dst + ".svpc_bak";
            if (File.Exists(bak)) File.Delete(bak);
            if (File.Exists(dst)) File.Move(dst, bak);
            try
            {
                File.Move(tmp, dst);
                if (File.Exists(bak)) File.Delete(bak);
            }
            catch
            {
                if (!File.Exists(dst) && File.Exists(bak)) File.Move(bak, dst);
                throw;
            }
        }

        private static string ComputeSignature(string sdvPath, string smapiPath, string tkPath)
        {
            long s1 = new FileInfo(sdvPath).Length;
            long s2 = new FileInfo(smapiPath).Length;
            long s3 = new FileInfo(tkPath).Length;
            return $"{PatchVersion}|{s1}|{s2}|{s3}";
        }

        private static void PatchStardewValley(string sdvPath, DefaultAssemblyResolver resolver)
        {
            byte[] raw = File.ReadAllBytes(sdvPath);
            using var ms = new MemoryStream(raw);
            using var sdv = AssemblyDefinition.ReadAssembly(ms, new ReaderParameters { AssemblyResolver = resolver });

            var prog = sdv.MainModule.Types.First(t => t.FullName == "StardewValley.Program");
            var getSdk = prog.Methods.First(m => m.Name == "get_sdk");
            var nullSdkCtor = sdv.MainModule.Types.First(t => t.FullName == "StardewValley.SDKs.NullSDKHelper")
                .Methods.First(m => m.IsConstructor && m.Parameters.Count == 0);

            int sdkPatches = 0;
            foreach (var ins in getSdk.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Newobj && ins.Operand is MethodReference mr &&
                    (mr.DeclaringType.Name == "SteamHelper" || mr.DeclaringType.Name == "GalaxyHelper" || mr.DeclaringType.Name == "RailHelper"))
                {
                    ins.Operand = nullSdkCtor;
                    sdkPatches++;
                }
            }
            if (sdkPatches == 0)
            {
                Program.Log("[AutoPatch] Stardew Valley.dll already patched.");
                return;
            }

            var game1 = sdv.MainModule.Types.First(t => t.FullName == "StardewValley.Game1");
            var canShot = game1.Methods.First(m => m.Name == "CanTakeScreenshots");
            canShot.Body.Instructions.Clear();
            canShot.Body.Variables.Clear();
            canShot.Body.ExceptionHandlers.Clear();
            var ilShot = canShot.Body.GetILProcessor();
            ilShot.Append(ilShot.Create(OpCodes.Ldc_I4_0));
            ilShot.Append(ilShot.Create(OpCodes.Ret));

            var pathCombine = sdv.MainModule.ImportReference(typeof(Path).GetMethod("Combine", new[] { typeof(string), typeof(string) }));
            void PatchAppData(string methodName)
            {
                var m = prog.Methods.FirstOrDefault(x => x.Name == methodName && x.Parameters.Count == 2);
                if (m == null) return;
                m.Body.Instructions.Clear();
                m.Body.Variables.Clear();
                m.Body.ExceptionHandlers.Clear();
                var il = m.Body.GetILProcessor();
                var hasPath = il.Create(OpCodes.Ldstr, "/switch/SVPC-NX/saves/StardewValley");
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Brtrue_S, hasPath));
                il.Append(il.Create(OpCodes.Ldstr, "/switch/SVPC-NX/saves/StardewValley"));
                il.Append(il.Create(OpCodes.Ret));
                il.Append(hasPath);
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Call, pathCombine));
                il.Append(il.Create(OpCodes.Ret));
            }
            PatchAppData("GetAppDataFolder");
            PatchAppData("GetLocalAppDataFolder");

            string tmp = sdvPath + ".tmp";
            sdv.Write(tmp);
            SafeReplace(tmp, sdvPath);
            Program.Log($"[AutoPatch] Patched Stardew Valley.dll (SDK={sdkPatches}, SD saves).");
        }

        private static void PatchSmapiToolkit(string tkPath, AssemblyDefinition bridgeAsm, DefaultAssemblyResolver resolver)
        {
            byte[] raw = File.ReadAllBytes(tkPath);
            using var ms = new MemoryStream(raw);
            using var tk = AssemblyDefinition.ReadAssembly(ms, new ReaderParameters { AssemblyResolver = resolver });

            var fu = tk.MainModule.GetType("StardewModdingAPI.Toolkit.Utilities.FileUtilities");
            bool already = fu.Methods.Where(x => x.Name == "GetFileHash").Any(m =>
                m.HasBody && m.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.DeclaringType.Name == "HashBridge"));
            if (already)
            {
                Program.Log("[AutoPatch] SMAPI.Toolkit.dll already patched.");
                return;
            }

            var hashM = tk.MainModule.ImportReference(bridgeAsm.MainModule.GetType("SvpcSmapiBridge.HashBridge").Methods.First(m => m.Name == "GetFileHash"));
            foreach (var m in fu.Methods.Where(x => x.Name == "GetFileHash"))
            {
                m.Body.Instructions.Clear();
                m.Body.ExceptionHandlers.Clear();
                m.Body.Variables.Clear();
                var il = m.Body.GetILProcessor();
                il.Emit(m.Parameters.Count == 1 ? OpCodes.Ldarg_0 : OpCodes.Ldarg_1);
                il.Emit(OpCodes.Call, hashM);
                il.Emit(OpCodes.Ret);
            }
            string tmp = tkPath + ".tmp";
            tk.Write(tmp);
            SafeReplace(tmp, tkPath);
            Program.Log("[AutoPatch] Patched SMAPI.Toolkit.dll (HashBridge).");
        }

        private static void PatchSmapi(string smapiPath, AssemblyDefinition bridgeAsm, DefaultAssemblyResolver resolver)
        {
            byte[] raw = File.ReadAllBytes(smapiPath);
            using var ms = new MemoryStream(raw);
            using var asm = AssemblyDefinition.ReadAssembly(ms, new ReaderParameters { AssemblyResolver = resolver });
            var mod = asm.MainModule;

            var score = mod.GetType("StardewModdingAPI.Framework.SCore");
            if (score.Methods.Any(m => m.Name == "SvpcUpdatePerfFlags"))
            {
                Program.Log("[AutoPatch] StardewModdingAPI.dll already patched.");
                return;
            }

            MethodReference ImportBridge(string typeName, string methodName)
            {
                var t = bridgeAsm.MainModule.GetType(typeName) ?? throw new Exception("Missing bridge type: " + typeName);
                return mod.ImportReference(t.Methods.First(x => x.Name == methodName));
            }
            void NoOp(MethodDefinition m)
            {
                m.Body.Instructions.Clear();
                m.Body.ExceptionHandlers.Clear();
                m.Body.Variables.Clear();
                m.Body.GetILProcessor().Emit(OpCodes.Ret);
            }

            // P1: LoadRawImageData -> ImageBridge
            var mcm = mod.GetType("StardewModdingAPI.Framework.ContentManagers.ModContentManager");
            var loadImg = mcm.Methods.First(m => m.Name == "LoadRawImageData");
            var imgBridgeRef = ImportBridge("SvpcSmapiBridge.ImageBridge", "LoadRawImageData");
            loadImg.Body.Instructions.Clear();
            loadImg.Body.ExceptionHandlers.Clear();
            loadImg.Body.Variables.Clear();
            var ilImg = loadImg.Body.GetILProcessor();
            if (loadImg.IsStatic) { ilImg.Emit(OpCodes.Ldarg_0); ilImg.Emit(OpCodes.Ldarg_1); }
            else { ilImg.Emit(OpCodes.Ldarg_1); ilImg.Emit(OpCodes.Ldarg_2); }
            ilImg.Emit(OpCodes.Call, imgBridgeRef);
            ilImg.Emit(OpCodes.Ret);

            // P2: LowLevelEnvironmentUtility
            var lleu = mod.GetType("StardewModdingAPI.Toolkit.Framework.LowLevelEnvironmentUtility");
            if (lleu != null)
            {
                var mAnd = lleu.Methods.FirstOrDefault(m => m.Name == "IsRunningAndroid");
                if (mAnd != null)
                {
                    mAnd.Body.Instructions.Clear(); mAnd.Body.ExceptionHandlers.Clear(); mAnd.Body.Variables.Clear();
                    var il = mAnd.Body.GetILProcessor(); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ret);
                }
                var mPlat = lleu.Methods.FirstOrDefault(m => m.Name == "DetectPlatform");
                if (mPlat != null)
                {
                    mPlat.Body.Instructions.Clear(); mPlat.Body.ExceptionHandlers.Clear(); mPlat.Body.Variables.Clear();
                    var il = mPlat.Body.GetILProcessor();
                    if (mPlat.ReturnType.FullName == "System.String") il.Emit(OpCodes.Ldstr, "Linux");
                    else il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Ret);
                }
            }

            // P3: No-ops
            var mmh = mod.GetType("MonoMod.Utils.MiniMonoModHotfix");
            if (mmh != null) foreach (var m in mmh.Methods.Where(x => x.Name == "Apply")) NoOp(m);
            var prog = mod.GetType("StardewModdingAPI.Program");
            if (prog != null) foreach (var m in prog.Methods.Where(x => x.Name == "PressAnyKeyToExit")) NoOp(m);
            var logMgr = mod.GetType("StardewModdingAPI.Framework.Logging.LogManager");
            if (logMgr != null) foreach (var m in logMgr.Methods.Where(x => x.Name == "PressAnyKeyToExit" || x.Name == "HandleMarkerFiles")) NoOp(m);
            foreach (var m in score.Methods.Where(x => x.Name == "LogContentIntegrityIssues" || x.Name == "CheckForSoftwareConflicts")) NoOp(m);

            // P4: CheckForUpdatesAsync
            var mUpdChk = score.Methods.First(x => x.Name == "CheckForUpdatesAsync");
            var taskCompleted = mod.ImportReference(typeof(System.Threading.Tasks.Task).GetProperty("CompletedTask").GetGetMethod());
            mUpdChk.Body.Instructions.Clear(); mUpdChk.Body.ExceptionHandlers.Clear(); mUpdChk.Body.Variables.Clear();
            var ilUpd = mUpdChk.Body.GetILProcessor(); ilUpd.Emit(OpCodes.Call, taskCompleted); ilUpd.Emit(OpCodes.Ret);

            // P5: SCore..ctor OS-mismatch bypass
            var sctor = score.Methods.First(x => x.IsConstructor && !x.IsStatic);
            var insList = sctor.Body.Instructions;
            for (int i = 0; i < insList.Count; i++)
            {
                if (insList[i].OpCode == OpCodes.Ldstr && insList[i].Operand is string s && s.Contains("Oops! You're running Windows"))
                {
                    for (int j = i - 1; j >= Math.Max(0, i - 8); j--)
                    {
                        if (insList[j].OpCode == OpCodes.Beq_S || insList[j].OpCode == OpCodes.Beq)
                        {
                            var target = (Instruction)insList[j].Operand;
                            int startIdx = j - 2;
                            insList[startIdx].OpCode = OpCodes.Br; insList[startIdx].Operand = target;
                            insList[startIdx + 1].OpCode = OpCodes.Nop; insList[startIdx + 1].Operand = null;
                            insList[j].OpCode = OpCodes.Nop; insList[j].Operand = null;
                            break;
                        }
                    }
                    break;
                }
            }

            // P6: Neutralize unsafe System.Console calls
            var keepConsole = new HashSet<string> { "Write", "WriteLine", "ReadLine", "get_Out", "get_Error", "get_In", "SetOut", "SetError", "SetIn" };
            foreach (var t in mod.GetTypes()) foreach (var m in t.Methods)
            {
                if (!m.HasBody) continue;
                var il = m.Body.GetILProcessor();
                foreach (var ins in m.Body.Instructions.ToList())
                {
                    if (ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt) continue;
                    if (ins.Operand is not MethodReference mr || mr.DeclaringType.FullName != "System.Console" || keepConsole.Contains(mr.Name)) continue;
                    if (mr.ReturnType.FullName == "System.Void")
                    {
                        if (mr.Parameters.Count == 0) { ins.OpCode = OpCodes.Nop; ins.Operand = null; }
                        else if (mr.Parameters.Count == 1) { ins.OpCode = OpCodes.Pop; ins.Operand = null; }
                        else if (mr.Parameters.Count == 2) { ins.OpCode = OpCodes.Pop; ins.Operand = null; il.InsertAfter(ins, il.Create(OpCodes.Pop)); }
                    }
                    else if (mr.Parameters.Count == 0 && mr.ReturnType.FullName == "System.Int32") { ins.OpCode = OpCodes.Ldc_I4; ins.Operand = 80; }
                    else if (mr.Parameters.Count == 0 && mr.ReturnType.FullName == "System.Boolean") { ins.OpCode = OpCodes.Ldc_I4_0; ins.Operand = null; }
                    else if (mr.Parameters.Count == 0 && mr.ReturnType.FullName == "System.String") { ins.OpCode = OpCodes.Ldstr; ins.Operand = ""; }
                    else if (mr.Parameters.Count == 0 && mr.ReturnType.FullName == "System.ConsoleColor") { ins.OpCode = OpCodes.Ldc_I4_7; ins.Operand = null; }
                }
            }

            // P8: BaseContentManager::RawLoad<T>
            var bcm = mod.GetType("StardewModdingAPI.Framework.ContentManagers.BaseContentManager");
            var rawLoad = bcm.Methods.First(x => x.Name == "RawLoad" && x.HasGenericParameters);
            var rlIns = rawLoad.Body.Instructions;
            var brFalse = rlIns.First(i => i.OpCode == OpCodes.Brfalse || i.OpCode == OpCodes.Brfalse_S);
            var elseStart = (Instruction)brFalse.Operand;
            var getNameRef = (MethodReference)rlIns.First(i => i.Operand is MethodReference mr && mr.Name == "get_Name").Operand;
            var cmTypeRef = (TypeReference)rlIns.First(i => i.OpCode == OpCodes.Ldtoken && i.Operand is TypeReference tr && tr.FullName == "Microsoft.Xna.Framework.Content.ContentManager").Operand;
            var cmLoadDef = cmTypeRef.Resolve().Methods.First(x => x.Name == "Load" && x.HasGenericParameters && x.GenericParameters.Count == 1 && x.Parameters.Count == 1 && x.Parameters[0].ParameterType.FullName == "System.String");
            var cmLoadGen = new GenericInstanceMethod(mod.ImportReference(cmLoadDef));
            cmLoadGen.GenericArguments.Add(rawLoad.GenericParameters[0]);
            var ilRl = rawLoad.Body.GetILProcessor();
            int idxBr = rlIns.IndexOf(brFalse);
            while (rlIns[idxBr + 1] != elseStart) rlIns.RemoveAt(idxBr + 1);
            ilRl.InsertBefore(elseStart, ilRl.Create(OpCodes.Ldarg_0));
            ilRl.InsertBefore(elseStart, ilRl.Create(OpCodes.Ldarg_1));
            ilRl.InsertBefore(elseStart, ilRl.Create(OpCodes.Callvirt, getNameRef));
            ilRl.InsertBefore(elseStart, ilRl.Create(OpCodes.Call, cmLoadGen));
            ilRl.InsertBefore(elseStart, ilRl.Create(OpCodes.Ret));

            // P9 & P12: PerfBridge fast-paths + 6Hz WorldWatcher + Per-step Render Bitmask
            var perfType = bridgeAsm.MainModule.GetType("SvpcSmapiBridge.PerfBridge");
            FieldReference ImportPerfField(string name) => mod.ImportReference(perfType.Fields.First(f => f.Name == name));
            MethodReference ImportPerfMethod(string name) => mod.ImportReference(perfType.Methods.First(m => m.Name == name));
            var fSkipW = ImportPerfField("SkipWorldWatcher");
            var fSkipR = ImportPerfField("SkipRendering");
            var fSkipRd = ImportPerfField("SkipRendered");
            var fRMask = ImportPerfField("RenderingMask");
            var fRdMask = ImportPerfField("RenderedMask");
            var mEnsureHook = ImportPerfMethod("EnsureGameRunnerHooked");
            var mSkipW = ImportPerfMethod("ShouldSkipWorldTick");

            var evMgrField = score.Fields.First(f => f.Name == "EventManager");
            var evMgrType = evMgrField.FieldType.Resolve();
            var mUpdateFlags = new MethodDefinition("SvpcUpdatePerfFlags", MethodAttributes.Private | MethodAttributes.HideBySig, mod.TypeSystem.Void);
            score.Methods.Add(mUpdateFlags);
            var ilF = mUpdateFlags.Body.GetILProcessor();
            ilF.Emit(OpCodes.Call, mEnsureHook);
            void EmitSkipFlag(string[] eventNames, FieldReference targetBoolField)
            {
                var lblTrue = ilF.Create(OpCodes.Ldc_I4_0);
                var lblDone = ilF.Create(OpCodes.Stsfld, targetBoolField);
                foreach (var en in eventNames)
                {
                    var ef = evMgrType.Fields.FirstOrDefault(f => f.Name == en);
                    if (ef == null) continue;
                    var hlRef = new MethodReference("get_HasListeners", mod.TypeSystem.Boolean, ef.FieldType) { HasThis = true };
                    ilF.Emit(OpCodes.Ldarg_0); ilF.Emit(OpCodes.Ldfld, evMgrField); ilF.Emit(OpCodes.Ldfld, ef);
                    ilF.Emit(OpCodes.Callvirt, hlRef); ilF.Emit(OpCodes.Brtrue, lblTrue);
                }
                ilF.Emit(OpCodes.Ldc_I4_1); ilF.Emit(OpCodes.Br, lblDone);
                ilF.Append(lblTrue); ilF.Append(lblDone);
            }
            EmitSkipFlag(new[] { "LocationListChanged","BuildingListChanged","DebrisListChanged","LargeTerrainFeatureListChanged","NpcListChanged","ObjectListChanged","ChestInventoryChanged","TerrainFeatureListChanged","FurnitureListChanged" }, fSkipW);
            EmitSkipFlag(new[] { "Rendering","RenderingWorld","RenderingActiveMenu","RenderingHud","RenderingStep" }, fSkipR);
            EmitSkipFlag(new[] { "RenderedWorld","RenderedActiveMenu","RenderedHud","RenderedStep" }, fSkipRd);
            ilF.Emit(OpCodes.Ret);

            var mOnUpd = score.Methods.First(m => m.Name == "OnGameUpdating");
            var ilOU = mOnUpd.Body.GetILProcessor();
            var ou0 = mOnUpd.Body.Instructions[0];
            ilOU.InsertBefore(ou0, ilOU.Create(OpCodes.Ldarg_0));
            ilOU.InsertBefore(ou0, ilOU.Create(OpCodes.Call, mUpdateFlags));

            void AddSkipGuard(MethodDefinition m, FieldReference flag)
            {
                var il = m.Body.GetILProcessor(); var first = m.Body.Instructions[0];
                il.InsertBefore(first, il.Create(OpCodes.Ldsfld, flag));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse_S, first));
                il.InsertBefore(first, il.Create(OpCodes.Ret));
            }
            AddSkipGuard(mod.GetType("StardewModdingAPI.Framework.StateTracking.WorldLocationsTracker").Methods.First(m => m.Name == "Update"), fSkipW);
            AddSkipGuard(score.Methods.First(m => m.Name == "OnRenderingStep"), fSkipR);
            AddSkipGuard(score.Methods.First(m => m.Name == "OnRenderedStep"), fSkipRd);

            // P10: BCL Search Directory
            var constType = mod.GetType("StardewModdingAPI.Constants");
            var cfgMethod = constType?.Methods.FirstOrDefault(m => m.Name == "ConfigureAssemblyResolver");
            var resolverType = mod.GetType("StardewModdingAPI.Framework.ModLoading.AssemblyDefinitionResolver");
            var tryAddMethod = resolverType?.Methods.FirstOrDefault(m => m.Name == "TryAddSearchDirectory" && m.Parameters.Count == 1);
            if (cfgMethod != null && cfgMethod.HasBody && tryAddMethod != null)
            {
                var il = cfgMethod.Body.GetILProcessor();
                var retIns = cfgMethod.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);
                var typeGetFromHandle = mod.ImportReference(typeof(Type).GetMethod("GetTypeFromHandle", new[] { typeof(RuntimeTypeHandle) }));
                var typeGetAsm = mod.ImportReference(typeof(Type).GetProperty("Assembly").GetGetMethod());
                var asmGetLoc = mod.ImportReference(typeof(System.Reflection.Assembly).GetProperty("Location").GetGetMethod());
                var pathGetDir = mod.ImportReference(typeof(Path).GetMethod("GetDirectoryName", new[] { typeof(string) }));
                var dirVar = new VariableDefinition(mod.TypeSystem.String);
                cfgMethod.Body.Variables.Add(dirVar); cfgMethod.Body.InitLocals = true;
                il.InsertBefore(retIns, il.Create(OpCodes.Ldarg_0)); il.InsertBefore(retIns, il.Create(OpCodes.Ldstr, "/mono/framework_net9.0")); il.InsertBefore(retIns, il.Create(OpCodes.Callvirt, tryAddMethod)); il.InsertBefore(retIns, il.Create(OpCodes.Pop));
                il.InsertBefore(retIns, il.Create(OpCodes.Ldtoken, mod.TypeSystem.Object)); il.InsertBefore(retIns, il.Create(OpCodes.Call, typeGetFromHandle)); il.InsertBefore(retIns, il.Create(OpCodes.Callvirt, typeGetAsm)); il.InsertBefore(retIns, il.Create(OpCodes.Callvirt, asmGetLoc)); il.InsertBefore(retIns, il.Create(OpCodes.Call, pathGetDir)); il.InsertBefore(retIns, il.Create(OpCodes.Stloc, dirVar));
                il.InsertBefore(retIns, il.Create(OpCodes.Ldloc, dirVar)); il.InsertBefore(retIns, il.Create(OpCodes.Brfalse, retIns));
                il.InsertBefore(retIns, il.Create(OpCodes.Ldarg_0)); il.InsertBefore(retIns, il.Create(OpCodes.Ldloc, dirVar)); il.InsertBefore(retIns, il.Create(OpCodes.Callvirt, tryAddMethod)); il.InsertBefore(retIns, il.Create(OpCodes.Pop));
            }

            // P11: FastLoadBridge
            var alType = mod.GetType("StardewModdingAPI.Framework.ModLoading.AssemblyLoader");
            var loadMethod = alType?.Methods.FirstOrDefault(m => m.Name == "Load" && m.Parameters.Count == 3);
            var rewriteField = alType?.Fields.FirstOrDefault(f => f.Name == "RewriteMods");
            if (loadMethod != null && loadMethod.HasBody && rewriteField != null)
            {
                var loadDirectRef = ImportBridge("SvpcSmapiBridge.FastLoadBridge", "LoadDirect");
                var il = loadMethod.Body.GetILProcessor(); var firstIns = loadMethod.Body.Instructions[0]; var popFallback = il.Create(OpCodes.Pop);
                il.InsertBefore(firstIns, il.Create(OpCodes.Ldarg_0)); il.InsertBefore(firstIns, il.Create(OpCodes.Ldfld, rewriteField)); il.InsertBefore(firstIns, il.Create(OpCodes.Brtrue, firstIns));
                il.InsertBefore(firstIns, il.Create(OpCodes.Ldarg_2)); il.InsertBefore(firstIns, il.Create(OpCodes.Call, loadDirectRef)); il.InsertBefore(firstIns, il.Create(OpCodes.Dup));
                il.InsertBefore(firstIns, il.Create(OpCodes.Brfalse, popFallback)); il.InsertBefore(firstIns, il.Create(OpCodes.Ret)); il.InsertBefore(firstIns, popFallback);
            }

            // P12: 6Hz WorldWatcher + Per-Step Render Bitmask
            var wltUpd = mod.GetType("StardewModdingAPI.Framework.StateTracking.WorldLocationsTracker")?.Methods.FirstOrDefault(m => m.Name == "Update" && m.Parameters.Count == 0);
            var swIns = wltUpd?.Body.Instructions.FirstOrDefault(i => i.OpCode == OpCodes.Ldsfld && i.Operand is FieldReference fr && fr.Name == "SkipWorldWatcher");
            if (swIns != null) { swIns.OpCode = OpCodes.Call; swIns.Operand = mSkipW; }

            MethodReference GetHasL(FieldDefinition f)
            {
                var cur = f.FieldType; var def = cur.Resolve();
                while (def != null)
                {
                    var m = def.Methods.FirstOrDefault(x => x.Name == "get_HasListeners");
                    if (m != null) return cur is GenericInstanceType git ? new MethodReference(m.Name, mod.ImportReference(m.ReturnType), mod.ImportReference(git)) { HasThis = true } : mod.ImportReference(m);
                    cur = def.BaseType; def = cur?.Resolve();
                }
                throw new Exception("get_HasListeners not found for " + f.Name);
            }
            var il12 = mUpdateFlags.Body.GetILProcessor();
            var ret12 = mUpdateFlags.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);
            var maskVar = new VariableDefinition(mod.TypeSystem.UInt32);
            mUpdateFlags.Body.Variables.Add(maskVar); mUpdateFlags.Body.InitLocals = true;
            void EmitMaskCalc((string ev, uint bit)[] pairs, FieldReference targetMask)
            {
                il12.InsertBefore(ret12, il12.Create(OpCodes.Ldc_I4_0)); il12.InsertBefore(ret12, il12.Create(OpCodes.Stloc, maskVar));
                foreach (var (ev, bit) in pairs)
                {
                    var ef = evMgrType.Fields.FirstOrDefault(f => f.Name == ev); if (ef == null) continue;
                    var nextLbl = il12.Create(OpCodes.Nop);
                    il12.InsertBefore(ret12, il12.Create(OpCodes.Ldarg_0)); il12.InsertBefore(ret12, il12.Create(OpCodes.Ldfld, evMgrField)); il12.InsertBefore(ret12, il12.Create(OpCodes.Ldfld, ef));
                    il12.InsertBefore(ret12, il12.Create(OpCodes.Callvirt, GetHasL(ef))); il12.InsertBefore(ret12, il12.Create(OpCodes.Brfalse, nextLbl));
                    il12.InsertBefore(ret12, il12.Create(OpCodes.Ldloc, maskVar)); il12.InsertBefore(ret12, il12.Create(OpCodes.Ldc_I4, unchecked((int)bit)));
                    il12.InsertBefore(ret12, il12.Create(OpCodes.Or)); il12.InsertBefore(ret12, il12.Create(OpCodes.Stloc, maskVar)); il12.InsertBefore(ret12, nextLbl);
                }
                il12.InsertBefore(ret12, il12.Create(OpCodes.Ldloc, maskVar)); il12.InsertBefore(ret12, il12.Create(OpCodes.Stsfld, targetMask));
            }
            EmitMaskCalc(new (string, uint)[] { ("Rendering", 0xFFFFFFFFu), ("RenderingStep", 0xFFFFFFFFu), ("RenderingWorld", 1u << 1), ("RenderingActiveMenu", 1u << 9), ("RenderingHud", 1u << 10) }, fRMask);
            EmitMaskCalc(new (string, uint)[] { ("RenderedStep", 0xFFFFFFFFu), ("RenderedWorld", 1u << 1), ("RenderedActiveMenu", 1u << 9), ("RenderedHud", 1u << 10) }, fRdMask);
            void GuardRenderStep(string methodName, FieldReference maskField)
            {
                var rm = score.Methods.FirstOrDefault(m => m.Name == methodName); if (rm == null || !rm.HasBody) return;
                var ilR = rm.Body.GetILProcessor(); var firstR = rm.Body.Instructions[0];
                ilR.InsertBefore(firstR, ilR.Create(OpCodes.Ldsfld, maskField)); ilR.InsertBefore(firstR, ilR.Create(OpCodes.Ldc_I4_1));
                ilR.InsertBefore(firstR, ilR.Create(OpCodes.Ldarg_1)); ilR.InsertBefore(firstR, ilR.Create(OpCodes.Shl));
                ilR.InsertBefore(firstR, ilR.Create(OpCodes.And)); ilR.InsertBefore(firstR, ilR.Create(OpCodes.Brtrue, firstR)); ilR.InsertBefore(firstR, ilR.Create(OpCodes.Ret));
            }
            GuardRenderStep("OnRenderingStep", fRMask);
            GuardRenderStep("OnRenderedStep", fRdMask);

            string tmp = smapiPath + ".tmp";
            asm.Write(tmp);
            SafeReplace(tmp, smapiPath);
            Program.Log("[AutoPatch] Patched StardewModdingAPI.dll (Patches 1-12).");
        }
    }
}