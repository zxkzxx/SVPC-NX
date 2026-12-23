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
        private const string PatchVersion = "SVPC-AUTOPATCH-1.0.2";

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

            EnsureRuntimeMetadataPatched(baseDir);
            EnsureHarmonyPatchAllGuarded(baseDir);
            EnsureSaveGameDirectStream(baseDir);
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

        private static void EnsureRuntimeMetadataPatched(string baseDir)
        {
            const string srmVersion = "SRM-NOMMAP-5";
            try
            {
                string fwDir = ResolveFrameworkDir();
                var targets = new List<string>();
                string fwSrm = Path.Combine(fwDir, "System.Reflection.Metadata.dll");
                if (File.Exists(fwSrm)) targets.Add(fwSrm);

                string libSrm = "/mono/lib_net9.0/System.Reflection.Metadata.dll";
                if (File.Exists(libSrm) && !targets.Contains(libSrm)) targets.Add(libSrm);

                string rootSrm = Path.Combine(baseDir, "System.Reflection.Metadata.dll");
                if (File.Exists(rootSrm) && !targets.Contains(rootSrm)) targets.Add(rootSrm);

                string intDir = Path.Combine(baseDir, "smapi-internal");
                string intSrm = Path.Combine(intDir, "System.Reflection.Metadata.dll");
                if (File.Exists(intSrm)) targets.Add(intSrm);

                string modsDir = Path.Combine(baseDir, "Mods");
                if (Directory.Exists(modsDir))
                {
                    try
                    {
                        foreach (var f in Directory.EnumerateFiles(modsDir, "System.Reflection.Metadata.dll", SearchOption.AllDirectories))
                            targets.Add(f);
                    }
                    catch { }
                }

                if (targets.Count == 0)
                {
                    Program.Log("[AutoPatch] No System.Reflection.Metadata.dll found, skipping.");
                    return;
                }

                string ComputeSrmSig()
                {
                    var parts = new List<string> { srmVersion };
                    foreach (var p in targets)
                    {
                        var fi = new FileInfo(p);
                        parts.Add($"{p}:{fi.Length}:{fi.LastWriteTimeUtc.Ticks}");
                    }
                    return string.Join("|", parts);
                }

                string srmStampPath = Path.Combine(baseDir, ".svpc_srm_stamp.txt");
                string curSig = ComputeSrmSig();
                if (File.Exists(srmStampPath))
                {
                    try
                    {
                        if (File.ReadAllText(srmStampPath).Trim() == curSig)
                            return;
                    }
                    catch { }
                }

                foreach (var srmPath in targets)
                {
                    bool patched = false;
                    string tmp = srmPath + ".svpc_tmp";
                    if (File.Exists(tmp)) File.Delete(tmp);

                    byte[] raw = File.ReadAllBytes(srmPath);
                    using (var ms = new MemoryStream(raw))
                    using (var resolver = new DefaultAssemblyResolver())
                    {
                        resolver.AddSearchDirectory(Path.GetDirectoryName(srmPath));
                        resolver.AddSearchDirectory(fwDir);
                        resolver.AddSearchDirectory(intDir);
                        resolver.AddSearchDirectory(baseDir);
                        using (var asm = AssemblyDefinition.ReadAssembly(ms, new ReaderParameters { AssemblyResolver = resolver }))
                        {
                            var t = asm.MainModule.GetType("System.Reflection.Internal.StreamMemoryBlockProvider");
                            if (t != null)
                            {
                                var ctor = t.Methods.FirstOrDefault(m => m.Name == ".ctor" && m.HasBody);
                                if (ctor != null)
                                {
                                    var ins = ctor.Body.Instructions;
                                    for (int i = 0; i < ins.Count - 4; i++)
                                    {
                                        if (ins[i].OpCode.Code == Code.Ldarg_1
                                            && ins[i + 1].OpCode.Code == Code.Isinst
                                            && ins[i + 2].OpCode.Code == Code.Ldnull
                                            && ins[i + 3].OpCode.Code == Code.Cgt_Un
                                            && ins[i + 4].OpCode.Code == Code.Stfld
                                            && ins[i + 4].Operand is FieldReference fr
                                            && fr.Name == "_useMemoryMap")
                                        {
                                            ins[i].OpCode = OpCodes.Ldc_I4_0; ins[i].Operand = null;
                                            ins[i + 1].OpCode = OpCodes.Nop; ins[i + 1].Operand = null;
                                            ins[i + 2].OpCode = OpCodes.Nop; ins[i + 2].Operand = null;
                                            ins[i + 3].OpCode = OpCodes.Nop; ins[i + 3].Operand = null;
                                            patched = true;
                                            break;
                                        }
                                    }
                                }

                                var tryMmap = t.Methods.FirstOrDefault(m => m.Name == "TryCreateMemoryMappedFileBlock" && m.HasBody && m.Parameters.Count == 3);
                                if (tryMmap != null && tryMmap.Body.Instructions.Count > 5)
                                {
                                    tryMmap.Body.Instructions.Clear();
                                    tryMmap.Body.Variables.Clear();
                                    tryMmap.Body.ExceptionHandlers.Clear();
                                    var il = tryMmap.Body.GetILProcessor();
                                    il.Emit(OpCodes.Ldarg_3);
                                    il.Emit(OpCodes.Ldnull);
                                    il.Emit(OpCodes.Stind_Ref);
                                    il.Emit(OpCodes.Ldc_I4_0);
                                    il.Emit(OpCodes.Ret);
                                    patched = true;
                                }
                            }

                            var mml = asm.MainModule.GetType("System.Reflection.Internal.MemoryMapLightUp");
                            var isAvail = mml?.Methods.FirstOrDefault(m => m.Name == "get_IsAvailable" && m.HasBody);
                            if (isAvail != null && isAvail.Body.Instructions.Count > 2)
                            {
                                MakeReturnFalse(isAvail);
                                patched = true;
                            }

                            if (patched)
                                asm.MainModule.Attributes |= ModuleAttributes.ILOnly; asm.Write(tmp);
                        }
                    }

                    if (patched)
                    {
                        SafeReplace(tmp, srmPath);
                        Program.Log("[AutoPatch] Patched SRM (no-mmap): " + srmPath);
                    }
                    else
                    {
                        Program.Log("[AutoPatch] SRM already patched: " + srmPath);
                    }
                }

                string newSig = ComputeSrmSig();
                try { File.WriteAllText(srmStampPath, newSig); } catch { }
            }
            catch (Exception ex)
            {
                Program.Log("[AutoPatch] SRM patch failed: " + ex);
            }
        }
        private static void EnsureSaveGameDirectStream(string baseDir)
        {
            const string ssVersion = "SDV-DIRECTSAVE-1";
            try
            {
                string sdvPath = Path.Combine(baseDir, "Stardew Valley.dll");
                if (!File.Exists(sdvPath)) return;

                string ssStampPath = Path.Combine(baseDir, ".svpc_savestream_stamp.txt");
                var fi = new FileInfo(sdvPath);
                string curSig = $"{ssVersion}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
                if (File.Exists(ssStampPath))
                {
                    try
                    {
                        if (File.ReadAllText(ssStampPath).Trim() == curSig)
                            return;
                    }
                    catch { }
                }

                bool patched = false;
                string tmp = sdvPath + ".svpc_ss_tmp";
                if (File.Exists(tmp)) File.Delete(tmp);

                byte[] raw = File.ReadAllBytes(sdvPath);
                using (var ms = new MemoryStream(raw))
                using (var resolver = new DefaultAssemblyResolver())
                {
                    resolver.AddSearchDirectory(baseDir);
                    resolver.AddSearchDirectory(Path.Combine(baseDir, "smapi-internal"));
                    try
                    {
                        string coreLoc = typeof(object).Assembly.Location;
                        if (!string.IsNullOrEmpty(coreLoc))
                            resolver.AddSearchDirectory(Path.GetDirectoryName(coreLoc));
                    }
                    catch { }
                    if (Directory.Exists("/mono/framework_net9.0"))
                        resolver.AddSearchDirectory("/mono/framework_net9.0");

                    var rp = new ReaderParameters
                    {
                        AssemblyResolver = resolver,
                        ReadSymbols = true
                    };
                    using (var asm = AssemblyDefinition.ReadAssembly(ms, rp))
                    {
                        var sg = asm.MainModule.GetType("StardewValley.SaveGame");
                        var en = sg?.NestedTypes.FirstOrDefault(nt => nt.Name.Contains("getSaveEnumerator"));
                        var mn = en?.Methods.FirstOrDefault(m => m.Name == "MoveNext" && m.HasBody);
                        if (mn != null)
                        {
                            var fstreamField = en.Fields.FirstOrDefault(f =>
                                f.Name.Contains("fstream") && f.FieldType.FullName == "System.IO.Stream");

                            if (fstreamField != null)
                            {
                                var ins = mn.Body.Instructions;
                                int idxCreate = -1;
                                for (int i = 0; i < ins.Count; i++)
                                {
                                    if (ins[i].OpCode.Code == Code.Call
                                        && ins[i].Operand is MethodReference mr
                                        && mr.DeclaringType.FullName == "System.Xml.XmlWriter"
                                        && mr.Name == "Create"
                                        && i + 6 < ins.Count
                                        && ins[i + 6].Operand is MethodReference serMr
                                        && serMr.Name == "Serialize"
                                        && serMr.FullName.Contains("SaveGame"))
                                    {
                                        idxCreate = i;
                                        break;
                                    }
                                }

                                if (idxCreate > 15)
                                {
                                    int idxMstream = -1;
                                    for (int j = idxCreate - 1; j >= idxCreate - 16; j--)
                                    {
                                        if (ins[j].OpCode.Code == Code.Ldfld
                                            && ins[j].Operand is FieldReference fr
                                            && fr.Name.Contains("mstream1"))
                                        {
                                            idxMstream = j;
                                            break;
                                        }
                                    }

                                    int idxClose = -1;
                                    for (int j = idxCreate + 7; j < Math.Min(ins.Count, idxCreate + 18); j++)
                                    {
                                        if (ins[j].OpCode.Code == Code.Callvirt
                                            && ins[j].Operand is MethodReference cmr
                                            && cmr.DeclaringType.FullName == "System.IO.Stream"
                                            && cmr.Name == "Close")
                                        {
                                            idxClose = j;
                                            break;
                                        }
                                    }

                                    if (idxMstream >= 0 && idxClose >= 0)
                                    {
                                        var flushMi = typeof(Stream).GetMethod("Flush", Type.EmptyTypes);
                                        var flushRef = asm.MainModule.ImportReference(flushMi);
                                        ins[idxMstream].Operand = fstreamField;
                                        ins[idxClose].Operand = flushRef;
                                        patched = true;
                                    }
                                }
                            }
                        }

                        if (patched)
                        {
                            var wp = new WriterParameters
                            {
                                WriteSymbols = asm.MainModule.HasSymbols
                            };
                            if (asm.MainModule.HasSymbols)
                                wp.SymbolWriterProvider = new EmbeddedPortablePdbWriterProvider();
                            asm.Write(tmp, wp);
                        }
                    }
                }

                if (patched)
                {
                    SafeReplace(tmp, sdvPath);
                    Program.Log("[AutoPatch] Patched SaveGame.getSaveEnumerator -> direct FileStream (0 MemoryStream).");

                    // Refresh main stamp if already present so SMAPI isn't re-patched
                    string mainStamp = Path.Combine(baseDir, ".svpc_patch_stamp.txt");
                    if (File.Exists(mainStamp))
                    {
                        string smapiPath = Path.Combine(baseDir, "StardewModdingAPI.dll");
                        string tkPath    = Path.Combine(baseDir, "smapi-internal", "SMAPI.Toolkit.dll");
                        try { File.WriteAllText(mainStamp, ComputeSignature(sdvPath, smapiPath, tkPath)); } catch { }
                    }
                }
                else
                {
                    Program.Log("[AutoPatch] SaveGame direct stream already patched or pattern absent.");
                }

                fi = new FileInfo(sdvPath);
                string newSig = $"{ssVersion}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
                try { File.WriteAllText(ssStampPath, newSig); } catch { }
            }
            catch (Exception ex)
            {
                Program.Log("[AutoPatch] SaveGame direct stream patch failed: " + ex);
            }
        }

        private static void EnsureHarmonyPatchAllGuarded(string baseDir)
        {
            EnsureHarmonyPatched(baseDir);
            EnsureMonoModPatched(baseDir);
        }

        private static void MakeNoOp(MethodDefinition m)
        {
            m.Body.Instructions.Clear();
            m.Body.Variables.Clear();
            m.Body.ExceptionHandlers.Clear();
            m.Body.GetILProcessor().Emit(OpCodes.Ret);
        }

        private static void MakeReturnNull(MethodDefinition m)
        {
            m.Body.Instructions.Clear();
            m.Body.Variables.Clear();
            m.Body.ExceptionHandlers.Clear();
            var il = m.Body.GetILProcessor();
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ret);
        }

        private static void MakeReturnFalse(MethodDefinition m)
        {
            m.Body.Instructions.Clear();
            m.Body.Variables.Clear();
            m.Body.ExceptionHandlers.Clear();
            var il = m.Body.GetILProcessor();
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);
        }

        private static string ResolveFrameworkDir()
        {
            string fwDir = "/mono/framework_net9.0";
            try
            {
                string coreLoc = typeof(object).Assembly.Location;
                if (!string.IsNullOrEmpty(coreLoc))
                {
                    string d = Path.GetDirectoryName(coreLoc);
                    if (!string.IsNullOrEmpty(d) && File.Exists(Path.Combine(d, "System.Private.CoreLib.dll")))
                        fwDir = d;
                }
            }
            catch { }
            return fwDir;
        }

        private static void EnsureHarmonyPatched(string baseDir)
        {
            const string hVersion = "HARMONY-NX-3";
            try
            {
                string intDir = Path.Combine(baseDir, "smapi-internal");
                string hPath = Path.Combine(intDir, "0Harmony.dll");
                string mmPath = Path.Combine(intDir, "MonoMod.Common.dll");
                if (!File.Exists(hPath))
                {
                    Program.Log("[AutoPatch] 0Harmony.dll not found, skipping.");
                    return;
                }

                string hStampPath = Path.Combine(baseDir, ".svpc_harmony_stamp.txt");
                var fi = new FileInfo(hPath);
                string curSig = $"{hVersion}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
                if (File.Exists(hStampPath))
                {
                    try
                    {
                        if (File.ReadAllText(hStampPath).Trim() == curSig)
                            return;
                    }
                    catch { }
                }

                string fwDir = ResolveFrameworkDir();
                bool patched = false;
                string tmp = hPath + ".svpc_tmp";
                if (File.Exists(tmp)) File.Delete(tmp);

                byte[] raw = File.ReadAllBytes(hPath);
                using (var ms = new MemoryStream(raw))
                using (var resolver = new DefaultAssemblyResolver())
                {
                    resolver.AddSearchDirectory(intDir);
                    resolver.AddSearchDirectory(baseDir);
                    resolver.AddSearchDirectory(fwDir);
                    using (var asm = AssemblyDefinition.ReadAssembly(ms, new ReaderParameters { AssemblyResolver = resolver }))
                    {
                        var hMod = asm.MainModule;

                        // 1a) Switch native detour icall + 18-IL DetourMethod via DetourHelper.get_Runtime().GetMethodHandle()
                        var mem = hMod.Types.FirstOrDefault(t => t.FullName == "HarmonyLib.Memory");
                        var det = mem?.Methods.FirstOrDefault(m => m.Name == "DetourMethod" && m.HasBody);
                        if (mem != null && det != null && (!mem.Methods.Any(m => m.Name == "SvpcHarmonyDetour") || det.Body.Instructions.Count != 18))
                        {
                            var icall = mem.Methods.FirstOrDefault(m => m.Name == "SvpcHarmonyDetour");
                            if (icall == null)
                            {
                                icall = new MethodDefinition("SvpcHarmonyDetour",
                                    MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig,
                                    hMod.TypeSystem.Int32);
                                icall.ImplAttributes = MethodImplAttributes.InternalCall | MethodImplAttributes.Runtime;
                                icall.Parameters.Add(new ParameterDefinition("orig", ParameterAttributes.None, hMod.TypeSystem.IntPtr));
                                icall.Parameters.Add(new ParameterDefinition("repl", ParameterAttributes.None, hMod.TypeSystem.IntPtr));
                                mem.Methods.Add(icall);
                            }

                            var mark = mem.Methods.FirstOrDefault(m => m.Name == "MarkForNoInlining");
                            if (mark != null && mark.HasBody) MakeNoOp(mark);
                            foreach (var n in new[] { "PadShortMethods", "DetourCompiledMethod" })
                            {
                                var m = mem.Methods.FirstOrDefault(x => x.Name == n);
                                if (m != null && m.HasBody) MakeNoOp(m);
                            }
                            var wj = mem.Methods.FirstOrDefault(x => x.Name == "WriteJump");
                            if (wj != null && wj.HasBody) MakeReturnNull(wj);

                            var srb = hMod.Types.FirstOrDefault(t => t.FullName == "HarmonyLib.StructReturnBuffer");
                            var hsrb = srb?.Methods.FirstOrDefault(m => m.Name == "HasStructReturnBuffer");
                            if (hsrb != null && hsrb.HasBody) MakeReturnFalse(hsrb);

                            if (File.Exists(mmPath))
                            {
                                using (var mmAsm = AssemblyDefinition.ReadAssembly(mmPath, new ReaderParameters { AssemblyResolver = resolver }))
                                {
                                    var dhType = mmAsm.MainModule.GetType("MonoMod.RuntimeDetour.DetourHelper");
                                    var getRuntime = hMod.ImportReference(dhType.Methods.First(m => m.Name == "get_Runtime"));
                                    var ilPlatDef = mmAsm.MainModule.GetType("MonoMod.RuntimeDetour.Platforms.DetourRuntimeILPlatform");
                                    var ilPlatRef = hMod.ImportReference(ilPlatDef);
                                    var getMethodHandle = hMod.ImportReference(ilPlatDef.Methods.First(m => m.Name == "GetMethodHandle" && m.Parameters.Count == 1));
                                    var rmhType = hMod.ImportReference(typeof(RuntimeMethodHandle));
                                    var getValue = hMod.ImportReference(typeof(RuntimeMethodHandle).GetProperty("Value").GetGetMethod());

                                    det.Body.Instructions.Clear();
                                    det.Body.Variables.Clear();
                                    det.Body.ExceptionHandlers.Clear();
                                    det.Body.InitLocals = true;
                                    var v0 = new VariableDefinition(rmhType);
                                    var v1 = new VariableDefinition(rmhType);
                                    det.Body.Variables.Add(v0);
                                    det.Body.Variables.Add(v1);
                                    var il = det.Body.GetILProcessor();
                                    il.Emit(OpCodes.Call, getRuntime);
                                    il.Emit(OpCodes.Castclass, ilPlatRef);
                                    il.Emit(OpCodes.Ldarg_0);
                                    il.Emit(OpCodes.Callvirt, getMethodHandle);
                                    il.Emit(OpCodes.Stloc, v0);
                                    il.Emit(OpCodes.Ldloca_S, v0);
                                    il.Emit(OpCodes.Call, getValue);
                                    il.Emit(OpCodes.Call, getRuntime);
                                    il.Emit(OpCodes.Castclass, ilPlatRef);
                                    il.Emit(OpCodes.Ldarg_1);
                                    il.Emit(OpCodes.Callvirt, getMethodHandle);
                                    il.Emit(OpCodes.Stloc, v1);
                                    il.Emit(OpCodes.Ldloca_S, v1);
                                    il.Emit(OpCodes.Call, getValue);
                                    il.Emit(OpCodes.Call, icall);
                                    il.Emit(OpCodes.Pop);
                                    il.Emit(OpCodes.Ldnull);
                                    il.Emit(OpCodes.Ret);
                                    patched = true;
                                }
                            }
                        }

                        // 1b) Replace BinaryFormatter in PatchInfoSerialization with in-memory cache
                        var pis = hMod.Types.FirstOrDefault(t => t.FullName == "HarmonyLib.PatchInfoSerialization");
                        var piType = hMod.Types.FirstOrDefault(t => t.FullName == "HarmonyLib.PatchInfo");
                        if (pis != null && piType != null && !pis.Fields.Any(f => f.Name == "_svpcCache"))
                        {
                            var piArrType = new ArrayType(piType);
                            var fCache = new FieldDefinition("_svpcCache", FieldAttributes.Private | FieldAttributes.Static, piArrType);
                            var fCount = new FieldDefinition("_svpcCount", FieldAttributes.Private | FieldAttributes.Static, hMod.TypeSystem.Int32);
                            pis.Fields.Add(fCache);
                            pis.Fields.Add(fCount);

                            var mSer = pis.Methods.FirstOrDefault(m => m.Name == "Serialize");
                            var mDes = pis.Methods.FirstOrDefault(m => m.Name == "Deserialize");
                            if (mSer != null && mSer.HasBody && mDes != null && mDes.HasBody)
                            {
                                mSer.Body.Instructions.Clear(); mSer.Body.Variables.Clear(); mSer.Body.ExceptionHandlers.Clear();
                                mSer.Body.InitLocals = true;
                                var vIdx = new VariableDefinition(hMod.TypeSystem.Int32);
                                var vBuf = new VariableDefinition(new ArrayType(hMod.TypeSystem.Byte));
                                mSer.Body.Variables.Add(vIdx); mSer.Body.Variables.Add(vBuf);
                                var sil = mSer.Body.GetILProcessor();
                                var lblReady = sil.Create(OpCodes.Ldsfld, fCount);
                                sil.Emit(OpCodes.Ldsfld, fCache); sil.Emit(OpCodes.Brtrue_S, lblReady);
                                sil.Emit(OpCodes.Ldc_I4, 8192); sil.Emit(OpCodes.Newarr, piType); sil.Emit(OpCodes.Stsfld, fCache);
                                sil.Append(lblReady); sil.Emit(OpCodes.Stloc, vIdx);
                                sil.Emit(OpCodes.Ldloc, vIdx); sil.Emit(OpCodes.Ldc_I4_1); sil.Emit(OpCodes.Add); sil.Emit(OpCodes.Stsfld, fCount);
                                sil.Emit(OpCodes.Ldsfld, fCache); sil.Emit(OpCodes.Ldloc, vIdx); sil.Emit(OpCodes.Ldarg_0); sil.Emit(OpCodes.Stelem_Ref);
                                sil.Emit(OpCodes.Ldc_I4_2); sil.Emit(OpCodes.Newarr, hMod.TypeSystem.Byte); sil.Emit(OpCodes.Stloc, vBuf);
                                sil.Emit(OpCodes.Ldloc, vBuf); sil.Emit(OpCodes.Ldc_I4_0); sil.Emit(OpCodes.Ldloc, vIdx); sil.Emit(OpCodes.Ldc_I4, 255); sil.Emit(OpCodes.And); sil.Emit(OpCodes.Conv_U1); sil.Emit(OpCodes.Stelem_I1);
                                sil.Emit(OpCodes.Ldloc, vBuf); sil.Emit(OpCodes.Ldc_I4_1); sil.Emit(OpCodes.Ldloc, vIdx); sil.Emit(OpCodes.Ldc_I4_8); sil.Emit(OpCodes.Shr); sil.Emit(OpCodes.Ldc_I4, 255); sil.Emit(OpCodes.And); sil.Emit(OpCodes.Conv_U1); sil.Emit(OpCodes.Stelem_I1);
                                sil.Emit(OpCodes.Ldloc, vBuf); sil.Emit(OpCodes.Ret);

                                mDes.Body.Instructions.Clear(); mDes.Body.Variables.Clear(); mDes.Body.ExceptionHandlers.Clear();
                                var dil = mDes.Body.GetILProcessor();
                                dil.Emit(OpCodes.Ldsfld, fCache);
                                dil.Emit(OpCodes.Ldarg_0); dil.Emit(OpCodes.Ldc_I4_0); dil.Emit(OpCodes.Ldelem_U1);
                                dil.Emit(OpCodes.Ldarg_0); dil.Emit(OpCodes.Ldc_I4_1); dil.Emit(OpCodes.Ldelem_U1); dil.Emit(OpCodes.Ldc_I4_8); dil.Emit(OpCodes.Shl);
                                dil.Emit(OpCodes.Or); dil.Emit(OpCodes.Ldelem_Ref); dil.Emit(OpCodes.Ret);
                                patched = true;
                            }
                        }

                        // 1c) Per-type PatchAll try/catch guard
                        var hType = hMod.GetType("HarmonyLib.Harmony");
                        var target = hType?.Methods.FirstOrDefault(m =>
                            m.HasBody
                            && m.Name.Contains("PatchAll")
                            && m.Parameters.Count == 1
                            && m.Parameters[0].ParameterType.FullName == "System.Type"
                            && m.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "CreateClassProcessor"));

                        if (target != null && target.Body.ExceptionHandlers.Count == 0)
                        {
                            var body = target.Body;
                            var il = body.GetILProcessor();
                            var origRet = body.Instructions[body.Instructions.Count - 1];
                            if (origRet.OpCode.Code == Code.Ret)
                            {
                                var exTypeRef = hMod.ImportReference(typeof(Exception));
                                var strTypeRef = hMod.ImportReference(typeof(string));
                                var fmtRef = hMod.ImportReference(typeof(string).GetMethod("Format", new[] { typeof(string), typeof(object), typeof(object) }));
                                var appendRef = hMod.ImportReference(typeof(File).GetMethod("AppendAllText", new[] { typeof(string), typeof(string) }));

                                var vEx = new VariableDefinition(exTypeRef);
                                var vMsg = new VariableDefinition(strTypeRef);
                                body.Variables.Add(vEx);
                                body.Variables.Add(vMsg);
                                body.InitLocals = true;

                                var tryStart = body.Instructions[0];
                                var finalRet = il.Create(OpCodes.Ret);
                                var leaveTry = il.Create(OpCodes.Leave, finalRet);
                                var catchStart = il.Create(OpCodes.Stloc, vEx);

                                il.Replace(origRet, leaveTry);
                                il.Append(catchStart);
                                il.Append(il.Create(OpCodes.Ldstr, "[SVPC-NX] PatchAll skipped {0}: {1}\n"));
                                il.Append(il.Create(OpCodes.Ldarg_1));
                                il.Append(il.Create(OpCodes.Ldloc, vEx));
                                il.Append(il.Create(OpCodes.Call, fmtRef));
                                il.Append(il.Create(OpCodes.Stloc, vMsg));
                                il.Append(il.Create(OpCodes.Ldstr, "/switch/SVPC-NX/boot.log"));
                                il.Append(il.Create(OpCodes.Ldloc, vMsg));
                                il.Append(il.Create(OpCodes.Call, appendRef));
                                il.Append(il.Create(OpCodes.Leave, finalRet));
                                il.Append(finalRet);

                                body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
                                {
                                    CatchType = exTypeRef,
                                    TryStart = tryStart,
                                    TryEnd = catchStart,
                                    HandlerStart = catchStart,
                                    HandlerEnd = finalRet
                                });
                                patched = true;
                            }
                        }

                        if (patched)
                            asm.Write(tmp);
                    }
                }

                if (patched)
                {
                    SafeReplace(tmp, hPath);
                    Program.Log("[AutoPatch] Patched 0Harmony.dll (18-IL DetourHelper handle + no-BinaryFormatter + PatchAll guard).");
                }
                else
                {
                    Program.Log("[AutoPatch] 0Harmony.dll already patched.");
                }

                fi = new FileInfo(hPath);
                string newSig = $"{hVersion}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
                try { File.WriteAllText(hStampPath, newSig); } catch { }
            }
            catch (Exception ex)
            {
                Program.Log("[AutoPatch] 0Harmony patch failed: " + ex);
            }
        }
        private static void EnsureMonoModPatched(string baseDir)
        {
            const string mmVersion = "MONOMOD-NX-3";
            try
            {
                string intDir = Path.Combine(baseDir, "smapi-internal");
                string mmPath = Path.Combine(intDir, "MonoMod.Common.dll");
                if (!File.Exists(mmPath))
                {
                    Program.Log("[AutoPatch] MonoMod.Common.dll not found, skipping.");
                    return;
                }

                string mmStampPath = Path.Combine(baseDir, ".svpc_monomod_stamp.txt");
                var fi = new FileInfo(mmPath);
                string curSig = $"{mmVersion}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
                if (File.Exists(mmStampPath))
                {
                    try
                    {
                        if (File.ReadAllText(mmStampPath).Trim() == curSig)
                            return;
                    }
                    catch { }
                }

                string fwDir = ResolveFrameworkDir();
                bool patched = false;
                string tmp = mmPath + ".svpc_tmp";
                if (File.Exists(tmp)) File.Delete(tmp);

                byte[] raw = File.ReadAllBytes(mmPath);
                using (var ms = new MemoryStream(raw))
                using (var resolver = new DefaultAssemblyResolver())
                {
                    resolver.AddSearchDirectory(intDir);
                    resolver.AddSearchDirectory(baseDir);
                    resolver.AddSearchDirectory(fwDir);
                    using (var asm = AssemblyDefinition.ReadAssembly(ms, new ReaderParameters { AssemblyResolver = resolver }))
                    {
                        var mMod = asm.MainModule;

                        // 2a) Skip _HookSelftest in DetourRuntimeILPlatform..ctor
                        var ilp = mMod.Types.FirstOrDefault(t => t.Name == "DetourRuntimeILPlatform");
                        var ctor = ilp?.Methods.FirstOrDefault(m => m.Name == ".ctor" && !m.IsStatic && m.HasBody);
                        if (ctor != null)
                        {
                            var cIns = ctor.Body.Instructions;
                            int cut = -1;
                            for (int i = 0; i < cIns.Count; i++)
                            {
                                if (cIns[i].OpCode == OpCodes.Ldstr && cIns[i].Operand is string s && s.Contains("Selftest"))
                                {
                                    cut = i;
                                    break;
                                }
                            }
                            if (cut > 0)
                            {
                                int retIdx = cut;
                                for (int i = cut - 1; i >= 0; i--)
                                {
                                    if (cIns[i].OpCode == OpCodes.Stfld || (cIns[i].OpCode == OpCodes.Call && cIns[i].Operand?.ToString()?.Contains("::.ctor") == true))
                                    {
                                        retIdx = i + 1;
                                        break;
                                    }
                                }
                                while (cIns.Count > retIdx) cIns.RemoveAt(cIns.Count - 1);
                                ctor.Body.ExceptionHandlers.Clear();
                                ctor.Body.GetILProcessor().Emit(OpCodes.Ret);
                                patched = true;
                            }
                        }

                        // 2b) Fix .NET 9 abstract LocalBuilder -> RuntimeLocalBuilder in CecilILGenerator..cctor
                        var cil = mMod.Types.FirstOrDefault(t => t.FullName == "MonoMod.Utils.Cil.CecilILGenerator");
                        var cctor = cil?.Methods.FirstOrDefault(m => m.Name == ".cctor" && m.HasBody);
                        if (cctor != null)
                        {
                            var getTypeStr = mMod.ImportReference(typeof(Type).GetMethod("GetType", new[] { typeof(string) }));
                            var ccIns = cctor.Body.Instructions;
                            for (int i = 0; i < ccIns.Count - 1; i++)
                            {
                                if (ccIns[i].OpCode == OpCodes.Ldtoken && ccIns[i].Operand?.ToString() == "System.Reflection.Emit.LocalBuilder"
                                    && ccIns[i + 1].OpCode == OpCodes.Call && ccIns[i + 1].Operand?.ToString()?.Contains("GetTypeFromHandle") == true)
                                {
                                    ccIns[i].OpCode = OpCodes.Ldstr;
                                    ccIns[i].Operand = "System.Reflection.Emit.RuntimeLocalBuilder";
                                    ccIns[i + 1].Operand = getTypeStr;
                                    patched = true;
                                    break;
                                }
                            }
                        }

                        // 2c) Fix .NET 9 Mono DynamicMethod field name: m_returnType -> _returnType
                        var dmdGen = mMod.Types.FirstOrDefault(t => t.FullName == "MonoMod.Utils.DMDEmitDynamicMethodGenerator");
                        var dmdCctor = dmdGen?.Methods.FirstOrDefault(m => m.Name == ".cctor" && m.HasBody);
                        if (dmdCctor != null)
                        {
                            foreach (var ins in dmdCctor.Body.Instructions)
                            {
                                if (ins.OpCode == OpCodes.Ldstr && ins.Operand is string s && s == "m_returnType")
                                {
                                    ins.Operand = "_returnType";
                                    patched = true;
                                }
                            }
                        }

                        // 2d) Fix .NET 9 Mono DynamicMethod field name: mhandle -> _mhandle
                        var monoPlat = mMod.Types.FirstOrDefault(t => t.FullName == "MonoMod.RuntimeDetour.Platforms.DetourRuntimeMonoPlatform");
                        var mpCctor = monoPlat?.Methods.FirstOrDefault(m => m.Name == ".cctor" && m.HasBody);
                        if (mpCctor != null)
                        {
                            foreach (var ins in mpCctor.Body.Instructions)
                            {
                                if (ins.OpCode == OpCodes.Ldstr && ins.Operand is string s && s == "mhandle")
                                {
                                    ins.Operand = "_mhandle";
                                    patched = true;
                                }
                            }
                        }

                        // 2e) Force DynamicMethodDefinition.Generate(object) to use "dynamicmethod" (skipVisibility)
                        var dmdDef = mMod.Types.FirstOrDefault(t => t.FullName == "MonoMod.Utils.DynamicMethodDefinition");
                        var genMeth = dmdDef?.Methods.FirstOrDefault(m => m.Name == "Generate" && m.Parameters.Count == 1 && m.HasBody);
                        if (genMeth != null)
                        {
                            var gIns = genMeth.Body.Instructions;
                            for (int i = 0; i < gIns.Count - 1; i++)
                            {
                                if (gIns[i].OpCode == OpCodes.Ldstr && gIns[i].Operand is string s && s == "MONOMOD_DMD_TYPE"
                                    && gIns[i + 1].OpCode == OpCodes.Call && gIns[i + 1].Operand?.ToString()?.Contains("GetEnvironmentVariable") == true)
                                {
                                    gIns[i].Operand = "dynamicmethod";
                                    gIns[i + 1].OpCode = OpCodes.Nop;
                                    gIns[i + 1].Operand = null;
                                    patched = true;
                                    break;
                                }
                            }
                        }

                        // 2f) Make DetourRuntime*Platform.GetMethodHandle public for 18-IL DetourMethod
                        foreach (var pt in mMod.Types)
                        {
                            if (pt.Namespace != "MonoMod.RuntimeDetour.Platforms") continue;
                            foreach (var gm in pt.Methods)
                            {
                                if (gm.Name == "GetMethodHandle" && gm.Parameters.Count == 1 && !gm.IsPublic)
                                {
                                    gm.IsFamily = false;
                                    gm.IsAssembly = false;
                                    gm.IsFamilyOrAssembly = false;
                                    gm.IsPublic = true;
                                    patched = true;
                                }
                            }
                        }

                        if (patched)
                            asm.Write(tmp);
                    }
                }

                if (patched)
                {
                    SafeReplace(tmp, mmPath);
                    Program.Log("[AutoPatch] Patched MonoMod.Common.dll (skip _HookSelftest + RuntimeLocalBuilder + _returnType + _mhandle + dynamicmethod).");
                }
                else
                {
                    Program.Log("[AutoPatch] MonoMod.Common.dll already patched.");
                }

                fi = new FileInfo(mmPath);
                string newSig = $"{mmVersion}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
                try { File.WriteAllText(mmStampPath, newSig); } catch { }
            }
            catch (Exception ex)
            {
                Program.Log("[AutoPatch] MonoMod.Common patch failed: " + ex);
            }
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
            AssemblyDefinition sdv;
            try
            {
                sdv = AssemblyDefinition.ReadAssembly(ms, new ReaderParameters
                {
                    AssemblyResolver = resolver,
                    ReadSymbols = true,
                    SymbolReaderProvider = new Mono.Cecil.Cil.EmbeddedPortablePdbReaderProvider()
                });
            }
            catch
            {
                ms.Position = 0;
                sdv = AssemblyDefinition.ReadAssembly(ms, new ReaderParameters { AssemblyResolver = resolver });
            }
            using var _sdvDisp = sdv;
            bool hasSymbols = sdv.MainModule.HasSymbols;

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
            if (hasSymbols)
                sdv.Write(tmp, new WriterParameters { WriteSymbols = true, SymbolWriterProvider = new Mono.Cecil.Cil.EmbeddedPortablePdbWriterProvider() });
            else
                sdv.Write(tmp);
            SafeReplace(tmp, sdvPath);
            Program.Log($"[AutoPatch] Patched Stardew Valley.dll (SDK={sdkPatches}, SD saves, pdb={hasSymbols}).");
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