using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewValley;
using StardewValley.Menus;

namespace SvpcSwitchHelper
{
    public sealed class ModEntry : Mod
    {
        internal const int SvpcTitleBtnId = 81190;
        internal const string CurrentVersion = "1.1.0";

        private static readonly FieldInfo TextEntryTargetField =
            typeof(TextEntryMenu).GetField("_target", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private ModConfig _config;
        private bool _hasGmcm;
        private bool? _lastCpuBoost;

        private ClickableComponent _titleBtn;
        private Rectangle _titleBtnBounds;
        private bool _titleBtnVisible;
        private TitleMenu _loggedTitleMenu;
        private bool _backBtnHidden;
        private ClickableTextureComponent _savedBackRef;
        private Rectangle _savedBackBounds;
        private float _savedBackScale;
        private float _savedBackBaseScale;
        private bool _savedBackVisible;

        private TextBox _lastHandledBox;
        private int _kbdCooldownTicks;
        private IClickableMenu _lastMenu;
        private int _menuDelayTicks;

        private readonly Stopwatch _fpsWatch = Stopwatch.StartNew();
        private int _fpsFrames;
        private int _currentFps;
        private string _overlayText = "";
        private int _overlayRefreshTicks;
        private bool _drewOverlayThisFrame;

        public override void Entry(IModHelper helper)
        {
            _config = helper.ReadConfig<ModConfig>();
            ApplyConfig();

            helper.Events.Content.AssetRequested += OnAssetRequested;
            helper.Events.GameLoop.GameLaunched += OnGameLaunched;
            helper.Events.GameLoop.UpdateTicked += OnUpdateTicked;
            helper.Events.Display.Rendering += OnRendering;
            helper.Events.Display.RenderedActiveMenu += OnRenderedActiveMenu;
            helper.Events.Display.Rendered += OnRendered;
            helper.Events.Display.RenderedStep += OnRenderedStep;
            helper.Events.Input.ButtonPressed += OnButtonPressed;
            helper.Events.GameLoop.ReturnedToTitle += OnReturnedToTitle;
            helper.Events.Player.Warped += OnPlayerWarped;
            helper.Events.GameLoop.DayEnding += OnDayEnding;
            helper.Events.GameLoop.Saved += OnSaved;
            helper.Events.GameLoop.DayStarted += OnDayStartedPre;
            helper.Events.GameLoop.DayStarted += OnDayStarted;
            helper.Events.Content.AssetsInvalidated += OnAssetsInvalidated;
            helper.Events.Content.AssetReady += OnAssetReady;
            ApplySwitchDeleteSavePatch();
            helper.Events.GameLoop.GameLaunched += (_, _) => ApplySpaceCoreStreamSavePatch();
            helper.Events.GameLoop.GameLaunched += (_, _) => ApplyGmcmScissorReusePatch();
                ApplyMapTileSheetCleanupPatch();
            LazyWaveBank.Install(Monitor);
        }

        private void ApplySwitchDeleteSavePatch()
        {
            try
            {
                var harmony = new HarmonyLib.Harmony("SVPC-NX.SwitchHelper");
                var target = typeof(StardewValley.Menus.LoadGameMenu).GetMethod(
                    "deleteFile",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public,
                    null,
                    new[] { typeof(int) },
                    null);
                var prefix = typeof(ModEntry).GetMethod(
                    nameof(LoadGameMenu_DeleteFile_Prefix),
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
                if (target != null && prefix != null)
                {
                    harmony.Patch(target, prefix: new HarmonyLib.HarmonyMethod(prefix));
                    this.Monitor.Log("[SwitchFS] Patched LoadGameMenu.deleteFile (libnx safe recursive delete).", LogLevel.Info);
                }
            }
            catch (Exception ex)
            {
                this.Monitor.Log($"[SwitchFS] Failed patching LoadGameMenu.deleteFile: {ex}", LogLevel.Warn);
            }
        }

        private static bool LoadGameMenu_DeleteFile_Prefix(StardewValley.Menus.LoadGameMenu __instance, int which)
        {
            try
            {
                var slots = __instance.MenuSlots;
                if (slots == null || which < 0 || which >= slots.Count)
                    return false;
                if (slots[which] is not StardewValley.Menus.LoadGameMenu.SaveFileSlot slot)
                    return false;
                string slotName = slot.Farmer?.slotName;
                if (string.IsNullOrEmpty(slotName))
                    return false;
                string saveDir = System.IO.Path.Combine(StardewValley.Program.GetSavesFolder(), slotName);
                SafeDeleteDirectory(saveDir);
                for (int i = 0; i < 50 && System.IO.Directory.Exists(saveDir); i++)
                    System.Threading.Thread.Sleep(100);
                return false;
            }
            catch (Exception ex)
            {
                System.Console.WriteLine("[SwitchFS] SafeDeleteDirectory error: " + ex);
                return true;
            }
        }

        private static System.Reflection.MethodInfo _scFindAndRemove;
        private static System.Reflection.FieldInfo _scSerializerMgrField;
        private static System.Reflection.FieldInfo _scFilenameField;
        private static System.Reflection.FieldInfo _scFarmerFilenameField;
        private static System.Reflection.MethodInfo _jsonSerializeObj;

        private void ApplySpaceCoreStreamSavePatch()
        {
            try
            {
                Type patcherType = null;
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    patcherType = asm.GetType("SpaceCore.Patches.SaveGamePatcher", false);
                    if (patcherType != null) break;
                }
                if (patcherType == null) return;

                var flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
                var target = patcherType.GetMethod("SerializeProxy", flags, null, new[] { typeof(System.Xml.XmlWriter), typeof(object) }, null);
                _scFindAndRemove = patcherType.GetMethod("FindAndRemoveModNodes", flags);
                _scSerializerMgrField = patcherType.GetField("SerializerManager", flags);
                if (target == null || _scFindAndRemove == null || _scSerializerMgrField == null) return;

                var mgrType = _scSerializerMgrField.FieldType;
                var instFlags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
                _scFilenameField = mgrType.GetField("Filename", instFlags);
                _scFarmerFilenameField = mgrType.GetField("FarmerFilename", instFlags);

                Type jsonConv = null;
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    jsonConv = asm.GetType("Newtonsoft.Json.JsonConvert", false);
                    if (jsonConv != null) break;
                }
                if (jsonConv != null)
                {
                    _jsonSerializeObj = jsonConv.GetMethod("SerializeObject", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public, null, new[] { typeof(object) }, null);
                }

                if (_scFilenameField == null || _scFarmerFilenameField == null || _jsonSerializeObj == null) return;

                var harmony = new HarmonyLib.Harmony("SVPC-NX.SwitchHelper.SpaceCoreSave");
                var prefix = typeof(ModEntry).GetMethod(nameof(SpaceCore_SerializeProxy_Prefix), flags);
                harmony.Patch(target, prefix: new HarmonyLib.HarmonyMethod(prefix));
                this.Monitor.Log("[SwitchFS] Patched SpaceCore SaveGamePatcher.SerializeProxy (temp FileStream, 0 MemoryStream).", LogLevel.Info);
            }
            catch (Exception ex)
            {
                this.Monitor.Log($"[SwitchFS] Failed patching SpaceCore SerializeProxy: {ex}", LogLevel.Warn);
            }
        }

        private static bool SpaceCore_SerializeProxy_Prefix(System.Xml.XmlWriter origWriter, object obj)
        {
            string savePath = StardewModdingAPI.Constants.CurrentSavePath;
            if (string.IsNullOrEmpty(savePath)) return true;
            string tmpFile = System.IO.Path.Combine(savePath, "_svpc_sc_tmp.xml");
            try
            {
                var serializer = StardewValley.SaveSerialization.SaveSerializer.GetSerializer(obj.GetType());
                using (var fs = new System.IO.FileStream(tmpFile, System.IO.FileMode.Create, System.IO.FileAccess.Write, System.IO.FileShare.None, 65536))
                using (var writer = System.Xml.XmlWriter.Create(fs, new System.Xml.XmlWriterSettings { CloseOutput = false }))
                {
                    serializer.Serialize(writer, obj);
                    writer.Flush();
                }

                var doc = new System.Xml.XmlDocument();
                doc.Load(tmpFile);
                var modNodes = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, string>>();
                _scFindAndRemove.Invoke(null, new object[] { doc, modNodes, "/1" });
                doc.WriteContentTo(origWriter);
                origWriter.Flush();
                doc = null;
                System.GC.Collect(System.GC.MaxGeneration, System.GCCollectionMode.Forced, true, true);

                object mgr = _scSerializerMgrField.GetValue(null);
                string filename = (serializer == StardewValley.SaveGame.farmerSerializer)
                    ? (string)_scFarmerFilenameField.GetValue(mgr)
                    : (string)_scFilenameField.GetValue(mgr);
                string json = (string)_jsonSerializeObj.Invoke(null, new object[] { modNodes });
                System.IO.File.WriteAllText(System.IO.Path.Combine(savePath, filename), json);
                return false;
            }
            catch (Exception ex)
            {
                System.Console.WriteLine("[SwitchFS] SpaceCore temp FileStream save failed, fallback: " + ex);
                return true;
            }
            finally
            {
                try { if (System.IO.File.Exists(tmpFile)) System.IO.File.Delete(tmpFile); } catch { }
            }
        }

        private static void SafeDeleteDirectory(string dir)
        {
            if (!System.IO.Directory.Exists(dir))
                return;
            string[] subdirs = System.IO.Directory.GetDirectories(dir);
            foreach (string sub in subdirs)
                SafeDeleteDirectory(sub);
            string[] files = System.IO.Directory.GetFiles(dir);
            foreach (string f in files)
            {
                try { System.IO.File.SetAttributes(f, System.IO.FileAttributes.Normal); } catch { }
                System.IO.File.Delete(f);
            }
            System.IO.Directory.Delete(dir, false);
        }

        private void OnAssetRequested(object sender, AssetRequestedEventArgs e)
        {
            if (e.NameWithoutLocale.IsEquivalentTo("Strings/UI") || e.NameWithoutLocale.IsEquivalentTo("Strings/StringsFromCSFiles"))
            {
                e.Edit(asset =>
                {
                    var dict = asset.AsDictionary<string, string>().Data;
                    foreach (var key in dict.Keys.ToList())
                    {
                        if (key.EndsWith("ExitToDesktop", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(dict[key], "Exit to Desktop", StringComparison.OrdinalIgnoreCase))
                        {
                            dict[key] = "Exit to HOME";
                        }
                    }
                }, AssetEditPriority.Late);
            }
        }

        private static readonly System.Reflection.MethodInfo _clearInactiveMines =
            typeof(StardewValley.Locations.MineShaft).GetMethod(
                "clearInactiveMines",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
                null,
                new[] { typeof(bool) },
                null);

        private void TryClearInactiveMines()
        {
            try { _clearInactiveMines?.Invoke(null, new object[] { false }); } catch { }
        }
        private const long WarpGcThresholdBytes = 750L * 1024L * 1024L;

        private void RunTransitionGc(string reason)
        {
            long beforeMb = GC.GetGCMemoryInfo().HeapSizeBytes / (1024 * 1024);
            CleanSingleplayerNetDeltas();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true, true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true, true);
            var info = GC.GetGCMemoryInfo();
            long afterMb = info.HeapSizeBytes / (1024 * 1024);
            long liveMb = GC.GetTotalMemory(false) / (1024 * 1024);
            long fragMb = info.FragmentedBytes / (1024 * 1024);
            long commitMb = info.TotalCommittedBytes / (1024 * 1024);
            Monitor.Log($"[MemGuard] {reason}: Heap {beforeMb}->{afterMb} MB | Live {liveMb} MB | Frag {fragMb} MB | Commit {commitMb} MB | TileSheets={GetTileSheetCacheCount()}", LogLevel.Trace);
            LogNativeXray(reason);
        }

        private void OnPlayerWarped(object sender, WarpedEventArgs e)
        {
            if (!e.IsLocalPlayer)
                return;
            if (e.OldLocation is StardewValley.Locations.MineShaft)
            {
                TryClearInactiveMines();
            }
            if (GC.GetGCMemoryInfo().HeapSizeBytes >= WarpGcThresholdBytes)
                RunTransitionGc($"Warped({e.NewLocation?.Name ?? "?"})");
        }

        private static System.Reflection.FieldInfo _xnaTileSheetsField;

        private void LogNativeXray(string reason)
        {
            try
            {
                var mi  = NativeBridge.TryGetNativeMallocInfo();
                long brkMb  = mi.brk >= 0 ? mi.brk / (1024 * 1024) : -1;
                long capMb  = mi.cap >= 0 ? mi.cap / (1024 * 1024) : -1;
                long liveMb = mi.live >= 0 ? mi.live / (1024 * 1024) : -1;
                long freeMb = mi.free >= 0 ? mi.free / (1024 * 1024) : -1;

                int tsEntries = 0, tsUniq = 0;
                long tsBytes = 0;
                var seen = new System.Collections.Generic.HashSet<object>();
                var dev = Game1.mapDisplayDevice;
                if (dev != null)
                {
                    if (_xnaTileSheetsField == null)
                        _xnaTileSheetsField = dev.GetType().GetField("m_tileSheetTextures", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                    if (_xnaTileSheetsField?.GetValue(dev) is System.Collections.IDictionary dict)
                    {
                        tsEntries = dict.Count;
                        foreach (object val in dict.Values)
                        {
                            if (val is Microsoft.Xna.Framework.Graphics.Texture2D tex && !tex.IsDisposed && seen.Add(tex))
                            {
                                tsUniq++;
                                tsBytes += (long)tex.Width * tex.Height * 4L;
                            }
                        }
                    }
                }

                int cCnt = 0;
                long cBytes = 0;
                if (Game1.content != null)
                {
                    var fLoaded = FindFieldInHierarchy(Game1.content.GetType(), "loadedAssets");
                    if (fLoaded?.GetValue(Game1.content) is System.Collections.IDictionary cdict)
                    {
                        foreach (object val in cdict.Values)
                        {
                            if (val is Microsoft.Xna.Framework.Graphics.Texture2D tex && !tex.IsDisposed)
                            {
                                cCnt++;
                                cBytes += (long)tex.Width * tex.Height * 4L;
                            }
                        }
                    }
                }
                Monitor.Log($"[MemXray] {reason}: N_brk={brkMb}/{capMb}MB N_live={liveMb}MB N_holes={freeMb}MB | TS={tsEntries}({tsUniq} uniq,{tsBytes/(1024*1024)}MB) | ContentTex={cCnt}({cBytes/(1024*1024)}MB)", LogLevel.Trace);
            }
            catch (Exception ex)
            {
                Monitor.Log($"[MemXray] {reason} err: {ex.Message}", LogLevel.Trace);
            }
        }

        private static int GetTileSheetCacheCount()
        {
            try
            {
                var dev = Game1.mapDisplayDevice;
                if (dev == null) return -1;
                if (_xnaTileSheetsField == null)
                    _xnaTileSheetsField = dev.GetType().GetField("m_tileSheetTextures", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                var dict = _xnaTileSheetsField?.GetValue(dev) as System.Collections.ICollection;
                return dict != null ? dict.Count : -1;
            }
            catch { return -1; }
        }

        private static void ClearNetDictOutgoing(object netObj)
        {
            if (netObj == null) return;
            try
            {
                var fOut = FindFieldInHierarchy(netObj.GetType(), "outgoingChanges");
                if (fOut != null)
                {
                    if (fOut.GetValue(netObj) is System.Collections.IList list && list.Count > 0)
                    {
                        list.Clear();
                        var mTrim = list.GetType().GetMethod("TrimExcess");
                        if (mTrim != null) mTrim.Invoke(list, null);
                    }
                    return;
                }
                var fEl = FindFieldInHierarchy(netObj.GetType(), "elements");
                if (fEl != null) { ClearNetDictOutgoing(fEl.GetValue(netObj)); return; }
                var fBase = FindFieldInHierarchy(netObj.GetType(), "baseDict");
                if (fBase != null) { ClearNetDictOutgoing(fBase.GetValue(netObj)); return; }
            }
            catch { }
        }

        private static void CleanNetFieldsTree(object netFieldsObj)
        {
            if (netFieldsObj == null) return;
            try
            {
                var fFields = FindFieldInHierarchy(netFieldsObj.GetType(), "fields");
                if (fFields != null && fFields.GetValue(netFieldsObj) is System.Collections.IEnumerable fields)
                {
                    foreach (var child in fields)
                    {
                        if (child != null) ClearNetDictOutgoing(child);
                    }
                }
            }
            catch { }
        }

        private static void CleanLocationNetDeltas(StardewValley.GameLocation loc)
        {
            if (loc == null) return;
            ClearNetDictOutgoing(loc.characters);
            ClearNetDictOutgoing(loc.objects);
            ClearNetDictOutgoing(loc.resourceClumps);
            ClearNetDictOutgoing(loc.terrainFeatures);
            ClearNetDictOutgoing(loc.largeTerrainFeatures);
            ClearNetDictOutgoing(loc.furniture);
            ClearNetDictOutgoing(loc.debris);
            ClearNetDictOutgoing(loc.buildings);
            CleanNetFieldsTree(loc.NetFields);
        }

        private static void CleanSingleplayerNetDeltas()
        {
            if (Context.IsMultiplayer || Game1.server != null) return;
            try
            {
                if (Game1.locations != null)
                {
                    foreach (var loc in Game1.locations)
                    {
                        if (loc == null) continue;
                        CleanLocationNetDeltas(loc);
                        if (loc.buildings != null)
                        {
                            foreach (var b in loc.buildings)
                            {
                                var indoors = b?.indoors?.Value;
                                if (indoors != null) CleanLocationNetDeltas(indoors);
                            }
                        }
                    }
                }
                CleanNetFieldsTree(Game1.player?.NetFields);
                if (Game1.netWorldState?.Value != null)
                    CleanNetFieldsTree(Game1.netWorldState.Value.NetFields);
            }
            catch { }
        }

        private static System.Reflection.FieldInfo FindFieldInHierarchy(System.Type t, string name)
        {
            while (t != null)
            {
                var f = t.GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                if (f != null) return f;
                t = t.BaseType;
            }
            return null;
        }

        private void ApplyMapTileSheetCleanupPatch()
        {
            try
            {
                var target = HarmonyLib.AccessTools.Method(typeof(GameLocation), "loadMap", new[] { typeof(string), typeof(bool) });
                if (target == null)
                {
                    Monitor.Log("[SwitchFS] GameLocation.loadMap(string,bool) not found.", LogLevel.Warn);
                    return;
                }
                var harmony = new HarmonyLib.Harmony("zxkzxx.SvpcNxSwitchHelper.MapTileSheetFix");
                var prefix = new HarmonyLib.HarmonyMethod(typeof(ModEntry), nameof(LoadMap_Prefix));
                var postfix = new HarmonyLib.HarmonyMethod(typeof(ModEntry), nameof(LoadMap_Postfix));
                harmony.Patch(target, prefix: prefix, postfix: postfix);
                Monitor.Log("[SwitchFS] Patched GameLocation.loadMap (dispose old TileSheets from mapDisplayDevice).", LogLevel.Info);
            }
            catch (Exception ex)
            {
                Monitor.Log($"[SwitchFS] Failed to patch GameLocation.loadMap: {ex.Message}", LogLevel.Warn);
            }
        }

        private static void LoadMap_Prefix(GameLocation __instance, out xTile.Map __state)
        {
            __state = __instance?.map;
        }

        private static void LoadMap_Postfix(GameLocation __instance, xTile.Map __state)
        {
            try
            {
                if (__state != null && !object.ReferenceEquals(__state, __instance?.map) && Game1.mapDisplayDevice != null)
                {
                    __state.DisposeTileSheets(Game1.mapDisplayDevice);
                }
            }
            catch { }
        }

        private void ApplyGmcmScissorReusePatch()
        {
            try
            {
                if (!Helper.ModRegistry.IsLoaded("spacechase0.GenericModConfigMenu"))
                    return;

                Type tableType = null;
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm.GetName().Name == "GenericModConfigMenu")
                    {
                        tableType = asm.GetType("SpaceShared.UI.Table");
                        break;
                    }
                }
                if (tableType == null)
                    return;

                var target = tableType.GetMethod(
                    "InScissorRectangle",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public,
                    null,
                    new[] { typeof(SpriteBatch), typeof(Rectangle), typeof(Action<SpriteBatch>) },
                    null
                );
                if (target == null)
                    return;

                var harmony = new HarmonyLib.Harmony("SVPC-NX.SwitchHelper.GmcmScissor");
                var prefix = typeof(ModEntry).GetMethod(nameof(GmcmInScissorRectanglePrefix), System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
                harmony.Patch(target, prefix: new HarmonyLib.HarmonyMethod(prefix));
                Monitor.Log("[SwitchFS] Patched GMCM Table.InScissorRectangle (reuse SpriteBatch, 0 alloc/frame).", LogLevel.Info);
            }
            catch (Exception ex)
            {
                Monitor.Log($"[SwitchFS] GMCM InScissorRectangle patch skipped: {ex.Message}", LogLevel.Trace);
            }
        }

        private static bool GmcmInScissorRectanglePrefix(SpriteBatch spriteBatch, Rectangle area, Action<SpriteBatch> draw)
        {
            if (spriteBatch == null || draw == null)
                return false;

            spriteBatch.End();
            var gd = Game1.graphics.GraphicsDevice;
            Rectangle prevScissor = gd.ScissorRectangle;
            try
            {
                gd.ScissorRectangle = area;
                spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp, null, Utility.ScissorEnabled);
                draw(spriteBatch);
                spriteBatch.End();
            }
            finally
            {
                gd.ScissorRectangle = prevScissor;
                spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp, null, null);
            }
            return false;
        }

        private void OnDayEnding(object sender, DayEndingEventArgs e)
        {
            TryClearInactiveMines();
            RunTransitionGc("DayEnding");
        }

        private void OnSaved(object sender, SavedEventArgs e)
        {
            RunTransitionGc("Saved");
        }

        private bool _inDayStartedBurst;
        private long _dayStartBaselineBytes;
        private long _lastBurstGcMs;
        private const long DayBurstStepBytes = 48L * 1024L * 1024L;

        [EventPriority(EventPriority.High + 1000)]
        private void OnDayStartedPre(object sender, DayStartedEventArgs e)
        {
            var info = GC.GetGCMemoryInfo();
            _inDayStartedBurst = true;
            _dayStartBaselineBytes = info.HeapSizeBytes;
            _lastBurstGcMs = _fpsWatch.ElapsedMilliseconds;
            long heapMb = info.HeapSizeBytes / (1024 * 1024);
            long liveMb = GC.GetTotalMemory(false) / (1024 * 1024);
            long commitMb = info.TotalCommittedBytes / (1024 * 1024);
            Monitor.Log($"[MemGuard] DayStarted(Pre): Heap {heapMb} MB | Live {liveMb} MB | Commit {commitMb} MB | TileSheets={GetTileSheetCacheCount()}", LogLevel.Trace);
        }

        private void OnAssetsInvalidated(object sender, AssetsInvalidatedEventArgs e)
        {
            int count = e.NamesWithoutLocale.Count;
            if (count < 5)
                return;
            long nowMs = _fpsWatch.ElapsedMilliseconds;
            if (nowMs - _lastBurstGcMs < 1500)
                return;
            long heapBytes = GC.GetGCMemoryInfo().HeapSizeBytes;
            if (!_inDayStartedBurst && heapBytes < 760L * 1024L * 1024L)
                return;
            _lastBurstGcMs = nowMs;
            RunTransitionGc($"Invalidated({count})");
            _dayStartBaselineBytes = GC.GetGCMemoryInfo().HeapSizeBytes;
        }

        private void OnAssetReady(object sender, AssetReadyEventArgs e)
        {
            if (!_inDayStartedBurst)
                return;
            long nowMs = _fpsWatch.ElapsedMilliseconds;
            if (nowMs - _lastBurstGcMs < 600)
                return;
            long heapBytes = GC.GetGCMemoryInfo().HeapSizeBytes;
            if (heapBytes >= _dayStartBaselineBytes + DayBurstStepBytes)
            {
                _lastBurstGcMs = nowMs;
                RunTransitionGc("DayBurst");
                _dayStartBaselineBytes = GC.GetGCMemoryInfo().HeapSizeBytes;
            }
        }

        [EventPriority(EventPriority.Low - 1000)]
        private void OnDayStarted(object sender, DayStartedEventArgs e)
        {
            _inDayStartedBurst = false;
            TryClearInactiveMines();
            RunTransitionGc("DayStarted");
        }

        private void OnGameLaunched(object sender, GameLaunchedEventArgs e)
        {
            _hasGmcm = Helper.ModRegistry.IsLoaded("spacechase0.GenericModConfigMenu");
            ApplyConfig();
            Monitor.Log($"SVPC-NX Switch Settings {CurrentVersion} ready (Docked={NativeBridge.TryIsDocked()}, GMCM={_hasGmcm}).", LogLevel.Info);
            LogNativeXray("GameLaunched");
        }

        private void OnReturnedToTitle(object sender, ReturnedToTitleEventArgs e)
        {
            _lastHandledBox = null;
            _loggedTitleMenu = null;
            _backBtnHidden = false;
            _savedBackRef = null;
            if (!_config.AutoCpuBoost)
                SetCpuBoostIfChanged(false);
        }

        private void SetCpuBoostIfChanged(bool enable)
        {
            if (_lastCpuBoost.HasValue && _lastCpuBoost.Value == enable)
                return;
            _lastCpuBoost = enable;
            NativeBridge.TrySetCpuBoost(enable);
        }

        private void ApplyConfig()
        {
            NativeBridge.TrySetForce720p(_config.Force720pDocked);
            NativeBridge.TrySetSwapAB(_config.SwapAB);
            if (!_config.AutoCpuBoost)
            {
                _lastCpuBoost = null;
                SetCpuBoostIfChanged(false);
            }
            _overlayRefreshTicks = 0;
        }

        private void SaveAndApply()
        {
            Helper.WriteConfig(_config);
            ApplyConfig();
        }

        private void OpenFromOptions(GameMenu gm)
        {
            Game1.playSound("bigSelect");
            Game1.activeClickableMenu = new SwitchSettingsMenu(_config, SaveAndApply, gm, fromTitleMenu: false, Monitor);
        }

        private void OpenFromTitle()
        {
            Game1.playSound("bigSelect");
            TitleMenu.subMenu = new SwitchSettingsMenu(_config, SaveAndApply, null, fromTitleMenu: true, Monitor);
            if (Game1.activeClickableMenu is TitleMenu tm) SyncTitleChrome(tm);
        }

        private bool IsTitleRootReady(out TitleMenu tm)
        {
            if (Game1.activeClickableMenu is TitleMenu t && TitleMenu.subMenu == null && t.titleInPosition && !t.isTransitioningButtons)
            {
                tm = t;
                return true;
            }
            tm = null;
            return false;
        }

        private static TextBox GetTextEntryTarget()
        {
            if (Game1.textEntry is TextEntryMenu tem && TextEntryTargetField != null)
                return TextEntryTargetField.GetValue(tem) as TextBox;
            return null;
        }

        private static void CloseTextEntryInTree(IClickableMenu menu)
        {
            var cur = menu;
            while (cur != null)
            {
                var child = cur.GetChildMenu();
                if (child is TextEntryMenu)
                {
                    try { child.exitThisMenuNoSound(); } catch { }
                    cur.SetChildMenu(null);
                    return;
                }
                cur = child;
            }
        }

        private static void CloseGameTextEntry()
        {
            if (Game1.textEntry != null)
            {
                try { Game1.closeTextEntry(); } catch { }
            }
            if (Game1.textEntry != null)
            {
                try { Game1.textEntry.exitThisMenuNoSound(); } catch { }
            }
            CloseTextEntryInTree(Game1.activeClickableMenu);
            if (TitleMenu.subMenu != null)
                CloseTextEntryInTree(TitleMenu.subMenu);
        }

        private void SyncTitleButton(TitleMenu tm)
        {
            if (tm.buttons == null || tm.buttons.Count == 0)
                return;

            ClickableComponent newBtn = tm.buttons.FirstOrDefault(b => string.Equals(b.name, "New", StringComparison.OrdinalIgnoreCase)) ?? tm.buttons[0];
            ClickableComponent exitBtn = tm.buttons.FirstOrDefault(b => string.Equals(b.name, "Exit", StringComparison.OrdinalIgnoreCase));
            int muteId = tm.muteMusicButton != null ? tm.muteMusicButton.myID : -1;
            int exitId = exitBtn != null ? exitBtn.myID : -1;

            int viewW = Game1.uiViewport.Width;
            int viewH = Game1.uiViewport.Height;

            ClickableComponent gmcmComp = null;
            if (tm.allClickableComponents != null)
            {
                if (newBtn.leftNeighborID >= 0 && newBtn.leftNeighborID != SvpcTitleBtnId && newBtn.leftNeighborID != muteId && newBtn.leftNeighborID != exitId)
                {
                    var cand = tm.getComponentWithID(newBtn.leftNeighborID);
                    if (cand != null && !ReferenceEquals(cand, _titleBtn) && cand.bounds.Width > 0 && cand.bounds.X < newBtn.bounds.Left)
                        gmcmComp = cand;
                }
                if (gmcmComp == null)
                {
                    gmcmComp = tm.allClickableComponents.FirstOrDefault(c =>
                        c != null
                        && c.myID != SvpcTitleBtnId
                        && !ReferenceEquals(c, tm.muteMusicButton)
                        && c.bounds.Width > 0
                        && c.bounds.Height > 0
                        && c.bounds.X >= 0
                        && c.bounds.Right <= newBtn.bounds.Left + 8
                        && c.bounds.Y >= viewH / 2);
                }
            }

            int leftMargin = newBtn.bounds.Left;
            int w, h, x, y;
            if (leftMargin >= 112)
            {
                w = Math.Min(116, Math.Max(76, leftMargin - 32));
                h = 46;
                if (gmcmComp != null)
                {
                    x = Math.Max(12, Math.Min(leftMargin - w - 16, gmcmComp.bounds.Center.X - w / 2));
                    y = Math.Max(80, gmcmComp.bounds.Top - h - 12);
                }
                else
                {
                    x = Math.Max(12, (leftMargin - w) / 2);
                    y = viewH - (_hasGmcm ? 176 : 84);
                }
            }
            else
            {
                w = 112;
                h = 44;
                x = tm.muteMusicButton != null ? tm.muteMusicButton.bounds.X : 16;
                y = tm.muteMusicButton != null ? tm.muteMusicButton.bounds.Bottom + 10 : 62;
            }

            _titleBtnBounds = new Rectangle(x, y, w, h);
            if (_titleBtn == null)
            {
                _titleBtn = new ClickableComponent(_titleBtnBounds, "svpc_nx_settings")
                {
                    myID = SvpcTitleBtnId
                };
            }
            else
            {
                _titleBtn.bounds = _titleBtnBounds;
            }

            if (tm.allClickableComponents != null)
            {
                if (!tm.allClickableComponents.Contains(_titleBtn))
                    tm.allClickableComponents.Add(_titleBtn);

                _titleBtn.rightNeighborID = newBtn.myID;
                _titleBtn.leftNeighborID = -1;
                _titleBtn.upNeighborID = muteId;

                if (gmcmComp != null && gmcmComp.myID >= 0)
                {
                    _titleBtn.downNeighborID = gmcmComp.myID;
                    gmcmComp.upNeighborID = SvpcTitleBtnId;
                    if (newBtn.leftNeighborID < 0 || newBtn.leftNeighborID == SvpcTitleBtnId)
                        newBtn.leftNeighborID = gmcmComp.myID;
                    if (gmcmComp.rightNeighborID < 0)
                        gmcmComp.rightNeighborID = newBtn.myID;
                }
                else
                {
                    _titleBtn.downNeighborID = -1;
                    if (newBtn.leftNeighborID < 0 || newBtn.leftNeighborID == muteId || newBtn.leftNeighborID == exitId)
                        newBtn.leftNeighborID = SvpcTitleBtnId;
                }

                if (tm.muteMusicButton != null && (tm.muteMusicButton.downNeighborID < 0 || tm.muteMusicButton.downNeighborID == newBtn.myID))
                    tm.muteMusicButton.downNeighborID = SvpcTitleBtnId;
            }

            if (!ReferenceEquals(_loggedTitleMenu, tm) && tm.allClickableComponents != null)
            {
                _loggedTitleMenu = tm;
                string gmcmInfo = gmcmComp != null ? $"{gmcmComp.myID}@{gmcmComp.bounds}" : "none";
                Monitor.Log($"TitleBtn placed at {_titleBtnBounds} (ui={viewW}x{viewH}, New={newBtn.bounds}, gmcm={gmcmInfo}, hasGmcm={_hasGmcm}, New.left={newBtn.leftNeighborID}, snappy={Game1.options.SnappyMenus}).", LogLevel.Info);
            }
        }

        private void SyncTitleChrome(TitleMenu tm)
        {
            if (tm == null) return;

            var wb = tm.windowedButton;
            if (wb != null)
            {
                int winId = wb.myID;
                wb.visible = false;
                wb.bounds = new Rectangle(-9999, -9999, 0, 0);
                wb.scale = 0f;
                wb.baseScale = 0f;

                if (tm.allClickableComponents != null)
                {
                    tm.allClickableComponents.Remove(wb);
                    if (winId >= 0)
                    {
                        foreach (var c in tm.allClickableComponents)
                        {
                            if (c == null) continue;
                            if (c.upNeighborID == winId) c.upNeighborID = -1;
                            if (c.downNeighborID == winId) c.downNeighborID = -1;
                            if (c.leftNeighborID == winId) c.leftNeighborID = -1;
                            if (c.rightNeighborID == winId) c.rightNeighborID = -1;
                        }
                    }
                }
                if (ReferenceEquals(tm.currentlySnappedComponent, wb))
                    tm.snapToDefaultClickableComponent();
            }

            var bb = tm.backButton;
            if (bb != null)
            {
                bool hideBack = TitleMenu.subMenu is SwitchSettingsMenu || TitleMenu.subMenu is UpdateDialogMenu;
                if (hideBack)
                {
                    if (!_backBtnHidden || !ReferenceEquals(_savedBackRef, bb) || (bb.bounds.X > -1000 && bb.bounds.Width > 0))
                    {
                        if (bb.bounds.X > -1000 && bb.bounds.Width > 0)
                        {
                            _savedBackBounds = bb.bounds;
                            _savedBackScale = bb.scale;
                            _savedBackBaseScale = bb.baseScale;
                            _savedBackVisible = bb.visible;
                            _savedBackRef = bb;
                        }
                        _backBtnHidden = true;
                    }
                    bb.visible = false;
                    bb.bounds = new Rectangle(-9999, -9999, 0, 0);
                    bb.scale = 0f;
                    bb.baseScale = 0f;
                }
                else if (_backBtnHidden && ReferenceEquals(_savedBackRef, bb))
                {
                    bb.visible = _savedBackVisible;
                    bb.bounds = _savedBackBounds;
                    bb.scale = _savedBackScale;
                    bb.baseScale = _savedBackBaseScale;
                    _backBtnHidden = false;
                    _savedBackRef = null;
                }
            }
        }

        private void OnRendering(object sender, RenderingEventArgs e)
        {
            if (Game1.activeClickableMenu is TitleMenu tm) SyncTitleChrome(tm);
            if (_config.EnableOnScreenKeyboard && Game1.textEntry != null)
                CloseGameTextEntry();
        }

        private void OnUpdateTicked(object sender, UpdateTickedEventArgs e)
        {
            if (!ReferenceEquals(Game1.activeClickableMenu, _lastMenu))
            {
                _lastMenu = Game1.activeClickableMenu;
                _menuDelayTicks = 6;
                _lastHandledBox = null;
            }
            if (_menuDelayTicks > 0) _menuDelayTicks--;
            if (_kbdCooldownTicks > 0) _kbdCooldownTicks--;

            bool inUpdater = Game1.activeClickableMenu is UpdateDialogMenu || TitleMenu.subMenu is UpdateDialogMenu;
            if (_config.AutoCpuBoost && !inUpdater)
            {
                bool busy = !Context.IsGameLaunched
                    || Game1.gameMode == Game1.loadingMode
                    || Game1.currentLoader != null
                    || Game1.activeClickableMenu is SaveGameMenu;
                SetCpuBoostIfChanged(busy);
            }

            if (Game1.activeClickableMenu is TitleMenu titleMenu) SyncTitleChrome(titleMenu);
            if (IsTitleRootReady(out var tm))
            {
                SyncTitleButton(tm);
                _titleBtnVisible = _titleBtnBounds.Width > 0;
            }
            else
            {
                _titleBtnVisible = false;
            }

            if (Game1.activeClickableMenu is GameMenu gm && gm.GetCurrentPage() is OptionsPage op)
            {
                if (!op.options.Any(o => o is SvpcOptionsButton))
                {
                    int insertIdx = op.options.Count > 0 ? 1 : 0;
                    op.options.Insert(insertIdx, new SvpcOptionsButton("Switch Settings", () => OpenFromOptions(gm)));
                }
            }

            if (_config.EnableOnScreenKeyboard)
            {
                bool hasGameKbd = Game1.textEntry != null;
                if (_kbdCooldownTicks > 0)
                {
                    if (hasGameKbd)
                        CloseGameTextEntry();
                }
                else
                {
                    TextBox tb = (Game1.keyboardDispatcher?.Subscriber as TextBox) ?? GetTextEntryTarget();
                    bool shouldOpen = (hasGameKbd && tb != null)
                        || (_menuDelayTicks == 0 && tb != null && tb.Selected && !ReferenceEquals(tb, _lastHandledBox));

                    if (shouldOpen)
                    {
                        _lastHandledBox = tb;
                        string initial = tb.Text ?? "";
                        int limit = tb.textLimit > 0 ? tb.textLimit : 64;

                        CloseGameTextEntry();

                        string res = NativeBridge.TryShowKeyboard("Enter text", initial, limit);
                        if (res != null)
                        {
                            if (tb.textLimit > 0 && res.Length > tb.textLimit)
                                res = res.Substring(0, tb.textLimit);
                            tb.Text = res;
                        }

                        tb.Selected = false;
                        if (Game1.keyboardDispatcher != null && ReferenceEquals(Game1.keyboardDispatcher.Subscriber, tb))
                            Game1.keyboardDispatcher.Subscriber = null;
                        CloseGameTextEntry();
                        _kbdCooldownTicks = 20;
                    }
                    else if (hasGameKbd)
                    {
                        CloseGameTextEntry();
                    }
                    else if (tb == null || !tb.Selected)
                    {
                        _lastHandledBox = null;
                    }
                }
            }

            if (_config.ShowPerfOverlay)
            {
                if (_overlayRefreshTicks <= 0)
                {
                    _overlayRefreshTicks = 30;
                    var m = NativeBridge.TryGetMemStats();
                    long monoUsed = GC.GetGCMemoryInfo().HeapSizeBytes / (1024 * 1024);
                    long monoTot = m.monoTot / (1024 * 1024);
                    long natUsed = m.natUsed / (1024 * 1024);
                    long natTot = m.natTot / (1024 * 1024);
                    long jitUsed = m.jitUsed / (1024 * 1024);
                    long jitTot = m.jitTot / (1024 * 1024);
                    _overlayText = $"FPS {_currentFps} | M {monoUsed}/{monoTot} | N {natUsed}/{natTot} | JIT {jitUsed}/{jitTot} MB";
                }
                else
                {
                    _overlayRefreshTicks--;
                }
            }
        }

        private void OnRenderedActiveMenu(object sender, RenderedActiveMenuEventArgs e)
        {
            if (!IsTitleRootReady(out var tm))
                return;

            if (_titleBtnBounds.Width <= 0)
                SyncTitleButton(tm);
            if (_titleBtnBounds.Width <= 0)
                return;

            int x = _titleBtnBounds.X;
            int y = _titleBtnBounds.Y;
            int w = _titleBtnBounds.Width;
            int h = _titleBtnBounds.Height;

            int mx = Game1.getMouseX(true);
            int my = Game1.getMouseY(true);
            bool snapped = Game1.options.SnappyMenus
                && tm.currentlySnappedComponent != null
                && tm.currentlySnappedComponent.myID == SvpcTitleBtnId;
            bool hov = snapped || _titleBtnBounds.Contains(mx, my);

            IClickableMenu.drawTextureBox(e.SpriteBatch, Game1.menuTexture, new Rectangle(0, 256, 60, 60),
                x, y, w, h, hov ? Color.Wheat : Color.White, 1f, drawShadow: true);

            string label = "SVPC-NX";
            Vector2 ts = Game1.smallFont.MeasureString(label);
            float scale = Math.Min(0.82f, (w - 22f) / Math.Max(1f, ts.X));
            Vector2 pos = new Vector2(x + (w - ts.X * scale) / 2f, y + (h - ts.Y * scale) / 2f + 1f);
            e.SpriteBatch.DrawString(Game1.smallFont, label, pos + new Vector2(1f, 1f), Color.Black * 0.25f, 0f, Vector2.Zero, scale, SpriteEffects.None, 0.9f);
            e.SpriteBatch.DrawString(Game1.smallFont, label, pos, Game1.textColor, 0f, Vector2.Zero, scale, SpriteEffects.None, 0.91f);

            var cursorZone = new Rectangle(x - 64, y - 64, w + 128, h + 128);
            if (cursorZone.Contains(mx, my))
                tm.drawMouse(e.SpriteBatch);
        }

        private void OnButtonPressed(object sender, ButtonPressedEventArgs e)
        {
            if (!_titleBtnVisible) return;
            if (e.Button != SButton.MouseLeft && e.Button != SButton.ControllerA) return;
            if (!IsTitleRootReady(out var tm)) return;

            bool snapped = Game1.options.SnappyMenus
                && tm.currentlySnappedComponent != null
                && tm.currentlySnappedComponent.myID == SvpcTitleBtnId;
            int mx = Game1.getMouseX(true);
            int my = Game1.getMouseY(true);

            if ((e.Button == SButton.ControllerA && snapped) || _titleBtnBounds.Contains(mx, my))
            {
                Helper.Input.Suppress(e.Button);
                OpenFromTitle();
            }
        }

        private void DrawPerfOverlay(SpriteBatch b)
        {
            if (string.IsNullOrEmpty(_overlayText)) return;
            Vector2 sz = Game1.smallFont.MeasureString(_overlayText) * 0.72f;
            var bg = new Rectangle(12, 12, (int)sz.X + 18, (int)sz.Y + 10);
            b.Draw(Game1.staminaRect, bg, Color.Black * 0.65f);
            b.DrawString(Game1.smallFont, _overlayText, new Vector2(21, 17), Color.LightYellow, 0f, Vector2.Zero, 0.72f, SpriteEffects.None, 1f);
        }

        [EventPriority(EventPriority.Low - 1000)]
        private void OnRenderedStep(object sender, RenderedStepEventArgs e)
        {
            if (!_config.ShowPerfOverlay) return;
            if (e.Step != StardewValley.Mods.RenderSteps.Overlays) return;
            DrawPerfOverlay(e.SpriteBatch);
            _drewOverlayThisFrame = true;
        }

        [EventPriority(EventPriority.Low - 1000)]
        private void OnRendered(object sender, RenderedEventArgs e)
        {
            if (!_config.ShowPerfOverlay)
            {
                _drewOverlayThisFrame = false;
                return;
            }
            _fpsFrames++;
            if (_fpsWatch.ElapsedMilliseconds >= 500)
            {
                _currentFps = (int)Math.Round(_fpsFrames * 1000.0 / _fpsWatch.ElapsedMilliseconds);
                _fpsFrames = 0;
                _fpsWatch.Restart();
            }
            if (!_drewOverlayThisFrame)
                DrawPerfOverlay(e.SpriteBatch);
            _drewOverlayThisFrame = false;
        }

        protected override void Dispose(bool disposing)
        {
            _lastCpuBoost = null;
            NativeBridge.TrySetCpuBoost(false);
            base.Dispose(disposing);
        }
    }
}