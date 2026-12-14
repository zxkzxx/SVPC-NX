using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static void CopyIfDifferent(string src, string dst) {
    if (!string.Equals(Path.GetFullPath(src), Path.GetFullPath(dst), StringComparison.OrdinalIgnoreCase))
        File.Copy(src, dst, true);
}

if (args.Length < 2) {
    Console.WriteLine("SVPC-NX Patcher (0.2.0)");
    Console.WriteLine("Usage: SvpcPatcher <Steam_Stardew_Valley_Dir> <Output_SD_Root> [--bridge <dll>] [--launcher <dll>] [--xml <dll>] [--copy-content]");
    return 1;
}

string steamDir    = Path.GetFullPath(args[0]);
string outRoot     = Path.GetFullPath(args[1]);
string outGame     = Path.Combine(outRoot, "switch", "SVPC-NX");
string outInt      = Path.Combine(outGame, "smapi-internal");
string bridgeArg   = null;
string launcherArg = null;
string xmlArg      = null;
bool copyContent   = false;
for (int i = 2; i < args.Length; i++) {
    if (args[i] == "--bridge" && i + 1 < args.Length) bridgeArg = Path.GetFullPath(args[++i]);
    else if (args[i] == "--launcher" && i + 1 < args.Length) launcherArg = Path.GetFullPath(args[++i]);
    else if (args[i] == "--xml" && i + 1 < args.Length) xmlArg = Path.GetFullPath(args[++i]);
    else if (args[i] == "--copy-content") copyContent = true;
}

if (!File.Exists(Path.Combine(steamDir, "Stardew Valley.dll"))) {
    Console.Error.WriteLine("[ERROR] Stardew Valley.dll not found in: " + steamDir);
    return 2;
}
Directory.CreateDirectory(outGame);
Directory.CreateDirectory(outInt);

string bridgeDll = Path.Combine(outGame, "SVPC-NX.SmapiBridge.dll");
if (bridgeArg != null && File.Exists(bridgeArg)) CopyIfDifferent(bridgeArg, bridgeDll);
else if (!File.Exists(bridgeDll)) {
    string besideExe = Path.Combine(AppContext.BaseDirectory, "SVPC-NX.SmapiBridge.dll");
    if (File.Exists(besideExe)) CopyIfDifferent(besideExe, bridgeDll);
}

void TryCopyOptional(string argPath, string fileName) {
    string dst = Path.Combine(outGame, fileName);
    if (argPath != null && File.Exists(argPath)) CopyIfDifferent(argPath, dst);
    else if (!File.Exists(dst)) {
        string beside = Path.Combine(AppContext.BaseDirectory, fileName);
        if (File.Exists(beside)) CopyIfDifferent(beside, dst);
    }
}
TryCopyOptional(launcherArg, "SVPC-NX.Launcher.dll");
TryCopyOptional(xmlArg, "SVPC-NX.XmlSerializers.dll");

// --- Step 1: Copy required vanilla DLLs (read-only from Steam) ---
string[] baseFiles = {
    "BmFont.dll", "CPExtBmFont.dll", "GalaxyCSharp.dll", "Lidgren.Network.dll",
    "MonoGame.Framework.dll", "SkiaSharp.dll", "Stardew Valley.deps.json",
    "StardewValley.GameData.dll", "Steamworks.NET.dll",
    "System.Data.HashFunction.Core.dll", "System.Data.HashFunction.Interfaces.dll",
    "System.Data.HashFunction.xxHash.dll", "TextCopy.dll", "xTile.dll"
};
int copiedBase = 0;
foreach (var f in baseFiles) {
    string s = Path.Combine(steamDir, f);
    if (File.Exists(s)) { File.Copy(s, Path.Combine(outGame, f), true); copiedBase++; }
}
Console.WriteLine($"[1/4] Copied {copiedBase} base game files from Steam (read-only).");

// --- Step 2: Patch Stardew Valley.dll ---
{
    var rp = new DefaultAssemblyResolver(); rp.AddSearchDirectory(steamDir);
    using var sdv = AssemblyDefinition.ReadAssembly(Path.Combine(steamDir, "Stardew Valley.dll"), new ReaderParameters { AssemblyResolver = rp, ReadWrite = false });
    var prog = sdv.MainModule.Types.First(t => t.FullName == "StardewValley.Program");
    var getSdk = prog.Methods.First(m => m.Name == "get_sdk");
    var nullSdkCtor = sdv.MainModule.Types.First(t => t.FullName == "StardewValley.SDKs.NullSDKHelper").Methods.First(m => m.IsConstructor && m.Parameters.Count == 0);
    int sdkPatches = 0;
    foreach (var ins in getSdk.Body.Instructions) {
        if (ins.OpCode == OpCodes.Newobj && ins.Operand is MethodReference mr &&
            (mr.DeclaringType.Name == "SteamHelper" || mr.DeclaringType.Name == "GalaxyHelper" || mr.DeclaringType.Name == "RailHelper")) {
            ins.Operand = nullSdkCtor; sdkPatches++;
        }
    }
    var game1 = sdv.MainModule.Types.First(t => t.FullName == "StardewValley.Game1");
    var canShot = game1.Methods.First(m => m.Name == "CanTakeScreenshots");
    canShot.Body.Instructions.Clear(); canShot.Body.Variables.Clear(); canShot.Body.ExceptionHandlers.Clear();
    var ilShot = canShot.Body.GetILProcessor(); ilShot.Append(ilShot.Create(OpCodes.Ldc_I4_0)); ilShot.Append(ilShot.Create(OpCodes.Ret));
    var pathCombine = sdv.MainModule.ImportReference(typeof(Path).GetMethod("Combine", new[] { typeof(string), typeof(string) })!);
    void PatchAppData(string methodName) {
        var m = prog.Methods.FirstOrDefault(x => x.Name == methodName && x.Parameters.Count == 2);
        if (m == null) return;
        m.Body.Instructions.Clear(); m.Body.Variables.Clear(); m.Body.ExceptionHandlers.Clear();
        var il = m.Body.GetILProcessor();
        var hasPath = il.Create(OpCodes.Ldstr, "/switch/SVPC-NX/saves/StardewValley");
        il.Append(il.Create(OpCodes.Ldarg_0)); il.Append(il.Create(OpCodes.Brtrue_S, hasPath));
        il.Append(il.Create(OpCodes.Ldstr, "/switch/SVPC-NX/saves/StardewValley")); il.Append(il.Create(OpCodes.Ret));
        il.Append(hasPath); il.Append(il.Create(OpCodes.Ldarg_0)); il.Append(il.Create(OpCodes.Call, pathCombine)); il.Append(il.Create(OpCodes.Ret));
    }
    PatchAppData("GetAppDataFolder");
    PatchAppData("GetLocalAppDataFolder");
    string outSdv = Path.Combine(outGame, "Stardew Valley.dll");
    sdv.Write(outSdv + ".tmp"); File.Move(outSdv + ".tmp", outSdv, true);
    Console.WriteLine($"[2/4] Patched Stardew Valley.dll (SDK={sdkPatches}, CanTakeScreenshots=false, SD saves) -> {new FileInfo(outSdv).Length:N0} B");
}

// --- Step 3: Check SMAPI installation ---
string srcSmapi = Path.Combine(steamDir, "StardewModdingAPI.dll");
string srcInt   = Path.Combine(steamDir, "smapi-internal");
if (!File.Exists(srcSmapi) || !Directory.Exists(srcInt)) {
    Console.WriteLine("[WARN] SMAPI not found in Steam folder. Vanilla Stardew Valley.dll is ready; install SMAPI PC v4.5.2+ and re-run for mod support.");
    return 0;
}
if (!File.Exists(bridgeDll)) {
    Console.Error.WriteLine("[ERROR] SVPC-NX.SmapiBridge.dll not found! Pass --bridge <path> or place it next to SvpcPatcher.exe.");
    return 3;
}

// Copy smapi-internal + deps.json + write config.user.json
string srcDeps = Path.Combine(steamDir, "StardewModdingAPI.deps.json");
if (File.Exists(srcDeps)) File.Copy(srcDeps, Path.Combine(outGame, "StardewModdingAPI.deps.json"), true);
int copiedInt = 0;
foreach (var f in Directory.GetFiles(srcInt)) {
    File.Copy(f, Path.Combine(outInt, Path.GetFileName(f)), true); copiedInt++;
}
string cfgUser = "{\n  \"CheckForUpdates\": false,\n  \"ListenForConsoleInput\": false,\n  \"UseCaseInsensitivePaths\": false,\n  \"RewriteMods\": false\n}\n";
File.WriteAllText(Path.Combine(outInt, "config.user.json"), cfgUser);
Console.WriteLine($"[3/4] Copied {copiedInt} smapi-internal files + wrote config.user.json.");

var resolver = new DefaultAssemblyResolver();
resolver.AddSearchDirectory(outGame);
resolver.AddSearchDirectory(outInt);
resolver.AddSearchDirectory(steamDir);
using var bridgeAsm = AssemblyDefinition.ReadAssembly(bridgeDll, new ReaderParameters { AssemblyResolver = resolver });

// --- Step 3b: Patch smapi-internal\\SMAPI.Toolkit.dll (MD5 -> HashBridge) ---
{
    string srcTk = Path.Combine(srcInt, "SMAPI.Toolkit.dll");
    string dstTk = Path.Combine(outInt, "SMAPI.Toolkit.dll");
    using var tk = AssemblyDefinition.ReadAssembly(srcTk, new ReaderParameters { AssemblyResolver = resolver, ReadWrite = false });
    var hashM = tk.MainModule.ImportReference(bridgeAsm.MainModule.GetType("SvpcSmapiBridge.HashBridge").Methods.First(m => m.Name == "GetFileHash"));
    var fu = tk.MainModule.GetType("StardewModdingAPI.Toolkit.Utilities.FileUtilities");
    int patchedHash = 0;
    foreach (var m in fu.Methods.Where(x => x.Name == "GetFileHash")) {
        m.Body.Instructions.Clear(); m.Body.ExceptionHandlers.Clear(); m.Body.Variables.Clear();
        var il = m.Body.GetILProcessor();
        il.Emit(m.Parameters.Count == 1 ? OpCodes.Ldarg_0 : OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, hashM);
        il.Emit(OpCodes.Ret);
        patchedHash++;
    }
    tk.Write(dstTk + ".tmp"); File.Move(dstTk + ".tmp", dstTk, true);
    Console.WriteLine($"      Patched SMAPI.Toolkit.dll (GetFileHash x{patchedHash} -> HashBridge) -> {new FileInfo(dstTk).Length:N0} B");
}

// --- Step 4: Patch StardewModdingAPI.dll (Patches 1-12 clean release) ---
{
    using var asm = AssemblyDefinition.ReadAssembly(srcSmapi, new ReaderParameters { AssemblyResolver = resolver, ReadWrite = false });
    var mod = asm.MainModule;
    MethodReference ImportBridge(string typeName, string methodName) {
        var t = bridgeAsm.MainModule.GetType(typeName) ?? throw new Exception("Missing bridge type: " + typeName);
        return mod.ImportReference(t.Methods.First(x => x.Name == methodName));
    }
    void NoOp(MethodDefinition m) {
        m.Body.Instructions.Clear(); m.Body.ExceptionHandlers.Clear(); m.Body.Variables.Clear();
        m.Body.GetILProcessor().Emit(OpCodes.Ret);
    }
    // P1: LoadRawImageData -> ImageBridge
    var mcm = mod.GetType("StardewModdingAPI.Framework.ContentManagers.ModContentManager");
    var loadImg = mcm.Methods.First(m => m.Name == "LoadRawImageData");
    var imgBridgeRef = ImportBridge("SvpcSmapiBridge.ImageBridge", "LoadRawImageData");
    loadImg.Body.Instructions.Clear(); loadImg.Body.ExceptionHandlers.Clear(); loadImg.Body.Variables.Clear();
    var ilImg = loadImg.Body.GetILProcessor();
    if (loadImg.IsStatic) { ilImg.Emit(OpCodes.Ldarg_0); ilImg.Emit(OpCodes.Ldarg_1); }
    else { ilImg.Emit(OpCodes.Ldarg_1); ilImg.Emit(OpCodes.Ldarg_2); }
    ilImg.Emit(OpCodes.Call, imgBridgeRef); ilImg.Emit(OpCodes.Ret);
    // P2: LowLevelEnvironmentUtility
    var lleu = mod.GetType("StardewModdingAPI.Toolkit.Framework.LowLevelEnvironmentUtility");
    if (lleu != null) {
        var mAnd = lleu.Methods.FirstOrDefault(m => m.Name == "IsRunningAndroid");
        if (mAnd != null) { mAnd.Body.Instructions.Clear(); mAnd.Body.ExceptionHandlers.Clear(); mAnd.Body.Variables.Clear(); var il = mAnd.Body.GetILProcessor(); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ret); }
        var mPlat = lleu.Methods.FirstOrDefault(m => m.Name == "DetectPlatform");
        if (mPlat != null) { mPlat.Body.Instructions.Clear(); mPlat.Body.ExceptionHandlers.Clear(); mPlat.Body.Variables.Clear(); var il = mPlat.Body.GetILProcessor(); if (mPlat.ReturnType.FullName == "System.String") il.Emit(OpCodes.Ldstr, "Linux"); else il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Ret); }
    }
    // P3: No-ops
    var mmh = mod.GetType("MonoMod.Utils.MiniMonoModHotfix");
    if (mmh != null) foreach (var m in mmh.Methods.Where(x => x.Name == "Apply")) NoOp(m);
    var prog = mod.GetType("StardewModdingAPI.Program");
    if (prog != null) foreach (var m in prog.Methods.Where(x => x.Name == "PressAnyKeyToExit")) NoOp(m);
    var logMgr = mod.GetType("StardewModdingAPI.Framework.Logging.LogManager");
    if (logMgr != null) foreach (var m in logMgr.Methods.Where(x => x.Name == "PressAnyKeyToExit" || x.Name == "HandleMarkerFiles")) NoOp(m);
    var score = mod.GetType("StardewModdingAPI.Framework.SCore");
    foreach (var m in score.Methods.Where(x => x.Name == "LogContentIntegrityIssues" || x.Name == "CheckForSoftwareConflicts")) NoOp(m);
    // P4: CheckForUpdatesAsync
    var mUpdChk = score.Methods.First(x => x.Name == "CheckForUpdatesAsync");
    var taskCompleted = mod.ImportReference(typeof(System.Threading.Tasks.Task).GetProperty("CompletedTask").GetGetMethod());
    mUpdChk.Body.Instructions.Clear(); mUpdChk.Body.ExceptionHandlers.Clear(); mUpdChk.Body.Variables.Clear();
    var ilUpd = mUpdChk.Body.GetILProcessor(); ilUpd.Emit(OpCodes.Call, taskCompleted); ilUpd.Emit(OpCodes.Ret);
    // P5: SCore..ctor OS-mismatch bypass
    var sctor = score.Methods.First(x => x.IsConstructor && !x.IsStatic);
    var insList = sctor.Body.Instructions;
    bool ctorPatched = false;
    for (int i = 0; i < insList.Count; i++) {
        if (insList[i].OpCode == OpCodes.Ldstr && insList[i].Operand is string s && s.Contains("Oops! You\x27re running Windows")) {
            for (int j = i - 1; j >= Math.Max(0, i - 8); j--) {
                if (insList[j].OpCode == OpCodes.Beq_S || insList[j].OpCode == OpCodes.Beq) {
                    var target = (Instruction)insList[j].Operand;
                    int startIdx = j - 2;
                    insList[startIdx].OpCode = OpCodes.Br; insList[startIdx].Operand = target;
                    insList[startIdx + 1].OpCode = OpCodes.Nop; insList[startIdx + 1].Operand = null;
                    insList[j].OpCode = OpCodes.Nop; insList[j].Operand = null;
                    ctorPatched = true; break;
                }
            }
            break;
        }
    }
    if (!ctorPatched) throw new Exception("Failed to locate SCore..ctor Oops! branch");
    // P6: Neutralize unsafe System.Console calls
    var keepConsole = new HashSet<string> { "Write", "WriteLine", "ReadLine", "get_Out", "get_Error", "get_In", "SetOut", "SetError", "SetIn" };
    foreach (var t in mod.GetTypes()) foreach (var m in t.Methods) {
        if (!m.HasBody) continue;
        var il = m.Body.GetILProcessor();
        foreach (var ins in m.Body.Instructions.ToList()) {
            if (ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt) continue;
            if (ins.Operand is not MethodReference mr || mr.DeclaringType.FullName != "System.Console" || keepConsole.Contains(mr.Name)) continue;
            if (mr.ReturnType.FullName == "System.Void") {
                if (mr.Parameters.Count == 0) { ins.OpCode = OpCodes.Nop; ins.Operand = null; }
                else if (mr.Parameters.Count == 1) { ins.OpCode = OpCodes.Pop; ins.Operand = null; }
                else if (mr.Parameters.Count == 2) { ins.OpCode = OpCodes.Pop; ins.Operand = null; il.InsertAfter(ins, il.Create(OpCodes.Pop)); }
            } else if (mr.Parameters.Count == 0 && mr.ReturnType.FullName == "System.Int32") { ins.OpCode = OpCodes.Ldc_I4; ins.Operand = 80; }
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
    ilRl.InsertBefore(elseStart, ilRl.Create(OpCodes.Ldarg_0)); ilRl.InsertBefore(elseStart, ilRl.Create(OpCodes.Ldarg_1));
    ilRl.InsertBefore(elseStart, ilRl.Create(OpCodes.Callvirt, getNameRef)); ilRl.InsertBefore(elseStart, ilRl.Create(OpCodes.Call, cmLoadGen));
    ilRl.InsertBefore(elseStart, ilRl.Create(OpCodes.Ret));
    // P9 & P12: PerfBridge fast-paths + MaxElapsedTime=34ms + 6Hz WorldWatcher + Per-step Render Bitmask
    var perfType = bridgeAsm.MainModule.GetType("SvpcSmapiBridge.PerfBridge");
    FieldReference ImportPerfField(string name) => mod.ImportReference(perfType.Fields.First(f => f.Name == name));
    MethodReference ImportPerfMethod(string name) => mod.ImportReference(perfType.Methods.First(m => m.Name == name));
    var fSkipW = ImportPerfField("SkipWorldWatcher"); var fSkipR = ImportPerfField("SkipRendering"); var fSkipRd = ImportPerfField("SkipRendered");
    var fRMask = ImportPerfField("RenderingMask"); var fRdMask = ImportPerfField("RenderedMask");
    var mEnsureHook = ImportPerfMethod("EnsureGameRunnerHooked"); var mSkipW = ImportPerfMethod("ShouldSkipWorldTick");
    var evMgrField = score.Fields.First(f => f.Name == "EventManager");
    var evMgrType = evMgrField.FieldType.Resolve();
    var mUpdateFlags = new MethodDefinition("SvpcUpdatePerfFlags", MethodAttributes.Private | MethodAttributes.HideBySig, mod.TypeSystem.Void);
    score.Methods.Add(mUpdateFlags);
    var ilF = mUpdateFlags.Body.GetILProcessor();
    ilF.Emit(OpCodes.Call, mEnsureHook);
    void EmitSkipFlag(string[] eventNames, FieldReference targetBoolField) {
        var lblTrue = ilF.Create(OpCodes.Ldc_I4_0); var lblDone = ilF.Create(OpCodes.Stsfld, targetBoolField);
        foreach (var en in eventNames) {
            var ef = evMgrType.Fields.FirstOrDefault(f => f.Name == en); if (ef == null) continue;
            var hlRef = new MethodReference("get_HasListeners", mod.TypeSystem.Boolean, ef.FieldType) { HasThis = true };
            ilF.Emit(OpCodes.Ldarg_0); ilF.Emit(OpCodes.Ldfld, evMgrField); ilF.Emit(OpCodes.Ldfld, ef); ilF.Emit(OpCodes.Callvirt, hlRef); ilF.Emit(OpCodes.Brtrue, lblTrue);
        }
        ilF.Emit(OpCodes.Ldc_I4_1); ilF.Emit(OpCodes.Br, lblDone); ilF.Append(lblTrue); ilF.Append(lblDone);
    }
    EmitSkipFlag(new[] { "LocationListChanged","BuildingListChanged","DebrisListChanged","LargeTerrainFeatureListChanged","NpcListChanged","ObjectListChanged","ChestInventoryChanged","TerrainFeatureListChanged","FurnitureListChanged" }, fSkipW);
    EmitSkipFlag(new[] { "Rendering","RenderingWorld","RenderingActiveMenu","RenderingHud","RenderingStep" }, fSkipR);
    EmitSkipFlag(new[] { "RenderedWorld","RenderedActiveMenu","RenderedHud","RenderedStep" }, fSkipRd);
    ilF.Emit(OpCodes.Ret);
    var mOnUpd = score.Methods.First(m => m.Name == "OnGameUpdating");
    var ilOU = mOnUpd.Body.GetILProcessor(); var ou0 = mOnUpd.Body.Instructions[0];
    ilOU.InsertBefore(ou0, ilOU.Create(OpCodes.Ldarg_0)); ilOU.InsertBefore(ou0, ilOU.Create(OpCodes.Call, mUpdateFlags));
    void AddSkipGuard(MethodDefinition m, FieldReference flag) {
        var il = m.Body.GetILProcessor(); var first = m.Body.Instructions[0];
        il.InsertBefore(first, il.Create(OpCodes.Ldsfld, flag)); il.InsertBefore(first, il.Create(OpCodes.Brfalse_S, first)); il.InsertBefore(first, il.Create(OpCodes.Ret));
    }
    AddSkipGuard(mod.GetType("StardewModdingAPI.Framework.StateTracking.WorldLocationsTracker").Methods.First(m => m.Name == "Update"), fSkipW);
    AddSkipGuard(score.Methods.First(m => m.Name == "OnRenderingStep"), fSkipR);
    AddSkipGuard(score.Methods.First(m => m.Name == "OnRenderedStep"), fSkipRd);
    // P10: BCL Search Directory
    var constType = mod.GetType("StardewModdingAPI.Constants");
    var cfgMethod = constType?.Methods.FirstOrDefault(m => m.Name == "ConfigureAssemblyResolver");
    var resolverType = mod.GetType("StardewModdingAPI.Framework.ModLoading.AssemblyDefinitionResolver");
    var tryAddMethod = resolverType?.Methods.FirstOrDefault(m => m.Name == "TryAddSearchDirectory" && m.Parameters.Count == 1);
    if (cfgMethod != null && cfgMethod.HasBody && tryAddMethod != null) {
        var il = cfgMethod.Body.GetILProcessor(); var retIns = cfgMethod.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);
        var typeGetFromHandle = mod.ImportReference(typeof(Type).GetMethod("GetTypeFromHandle", new[] { typeof(RuntimeTypeHandle) }));
        var typeGetAsm = mod.ImportReference(typeof(Type).GetProperty("Assembly")!.GetGetMethod());
        var asmGetLoc = mod.ImportReference(typeof(System.Reflection.Assembly).GetProperty("Location")!.GetGetMethod());
        var pathGetDir = mod.ImportReference(typeof(Path).GetMethod("GetDirectoryName", new[] { typeof(string) }));
        var dirVar = new VariableDefinition(mod.TypeSystem.String); cfgMethod.Body.Variables.Add(dirVar); cfgMethod.Body.InitLocals = true;
        il.InsertBefore(retIns, il.Create(OpCodes.Ldarg_0)); il.InsertBefore(retIns, il.Create(OpCodes.Ldstr, "/mono/framework_net9.0")); il.InsertBefore(retIns, il.Create(OpCodes.Callvirt, tryAddMethod)); il.InsertBefore(retIns, il.Create(OpCodes.Pop));
        il.InsertBefore(retIns, il.Create(OpCodes.Ldtoken, mod.TypeSystem.Object)); il.InsertBefore(retIns, il.Create(OpCodes.Call, typeGetFromHandle)); il.InsertBefore(retIns, il.Create(OpCodes.Callvirt, typeGetAsm)); il.InsertBefore(retIns, il.Create(OpCodes.Callvirt, asmGetLoc)); il.InsertBefore(retIns, il.Create(OpCodes.Call, pathGetDir)); il.InsertBefore(retIns, il.Create(OpCodes.Stloc, dirVar));
        il.InsertBefore(retIns, il.Create(OpCodes.Ldloc, dirVar)); il.InsertBefore(retIns, il.Create(OpCodes.Brfalse, retIns));
        il.InsertBefore(retIns, il.Create(OpCodes.Ldarg_0)); il.InsertBefore(retIns, il.Create(OpCodes.Ldloc, dirVar)); il.InsertBefore(retIns, il.Create(OpCodes.Callvirt, tryAddMethod)); il.InsertBefore(retIns, il.Create(OpCodes.Pop));
    }
    // P11: FastLoadBridge
    var alType = mod.GetType("StardewModdingAPI.Framework.ModLoading.AssemblyLoader");
    var loadMethod = alType?.Methods.FirstOrDefault(m => m.Name == "Load" && m.Parameters.Count == 3);
    var rewriteField = alType?.Fields.FirstOrDefault(f => f.Name == "RewriteMods");
    if (loadMethod != null && loadMethod.HasBody && rewriteField != null) {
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
    MethodReference GetHasL(FieldDefinition f) {
        var cur = f.FieldType; var def = cur.Resolve();
        while (def != null) {
            var m = def.Methods.FirstOrDefault(x => x.Name == "get_HasListeners");
            if (m != null) return cur is GenericInstanceType git ? new MethodReference(m.Name, mod.ImportReference(m.ReturnType), mod.ImportReference(git)) { HasThis = true } : mod.ImportReference(m);
            cur = def.BaseType; def = cur?.Resolve();
        }
        throw new Exception("get_HasListeners not found for " + f.Name);
    }
    var il12 = mUpdateFlags.Body.GetILProcessor(); var ret12 = mUpdateFlags.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);
    var maskVar = new VariableDefinition(mod.TypeSystem.UInt32); mUpdateFlags.Body.Variables.Add(maskVar); mUpdateFlags.Body.InitLocals = true;
    void EmitMaskCalc((string ev, uint bit)[] pairs, FieldReference targetMask) {
        il12.InsertBefore(ret12, il12.Create(OpCodes.Ldc_I4_0)); il12.InsertBefore(ret12, il12.Create(OpCodes.Stloc, maskVar));
        foreach (var (ev, bit) in pairs) {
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
    void GuardRenderStep(string methodName, FieldReference maskField) {
        var rm = score.Methods.FirstOrDefault(m => m.Name == methodName); if (rm == null || !rm.HasBody) return;
        var ilR = rm.Body.GetILProcessor(); var firstR = rm.Body.Instructions[0];
        ilR.InsertBefore(firstR, ilR.Create(OpCodes.Ldsfld, maskField)); ilR.InsertBefore(firstR, ilR.Create(OpCodes.Ldc_I4_1));
        ilR.InsertBefore(firstR, ilR.Create(OpCodes.Ldarg_1)); ilR.InsertBefore(firstR, ilR.Create(OpCodes.Shl));
        ilR.InsertBefore(firstR, ilR.Create(OpCodes.And)); ilR.InsertBefore(firstR, ilR.Create(OpCodes.Brtrue, firstR)); ilR.InsertBefore(firstR, ilR.Create(OpCodes.Ret));
    }
    GuardRenderStep("OnRenderingStep", fRMask); GuardRenderStep("OnRenderedStep", fRdMask);
    string dstSmapi = Path.Combine(outGame, "StardewModdingAPI.dll");
    asm.Write(dstSmapi + ".tmp"); File.Move(dstSmapi + ".tmp", dstSmapi, true);
    Console.WriteLine($"[4/4] Patched StardewModdingAPI.dll (Patches 1-12 clean) -> {new FileInfo(dstSmapi).Length:N0} B");
}
string monoDir = Path.Combine(outRoot, "mono");
Directory.CreateDirectory(monoDir);
string iniPath = Path.Combine(monoDir, "config.ini");
if (!File.Exists(iniPath)) {
    File.WriteAllText(iniPath, "logging = false\nexit_process_on_end = true\ndefault_assembly = /switch/SVPC-NX/SVPC-NX.Launcher.dll\n");
}
if (copyContent) {
    string srcContent = Path.Combine(steamDir, "Content");
    string dstContent = Path.Combine(outGame, "Content");
    if (Directory.Exists(srcContent)) {
        int copiedC = 0;
        foreach (var file in Directory.EnumerateFiles(srcContent, "*", SearchOption.AllDirectories)) {
            string rel = Path.GetRelativePath(srcContent, file);
            string target = Path.Combine(dstContent, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (!File.Exists(target) || new FileInfo(target).Length != new FileInfo(file).Length) {
                File.Copy(file, target, true);
                copiedC++;
            }
        }
        Console.WriteLine($"[Content] Synced {copiedC} files to switch\\SVPC-NX\\Content\\.");
    }
}
Console.WriteLine(copyContent ? "ALL DONE! Copy the output folder to your Switch SD card." : "ALL DONE! Copy Content\\ from your Steam Stardew Valley folder into switch\\SVPC-NX\\Content\\ (or re-run with --copy-content), then copy to your Switch SD card.");
return 0;