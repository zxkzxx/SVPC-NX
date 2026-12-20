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
        internal const string CurrentVersion = "1.0.1";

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
            helper.Events.Input.ButtonPressed += OnButtonPressed;
            helper.Events.GameLoop.ReturnedToTitle += OnReturnedToTitle;
            ApplySwitchDeleteSavePatch();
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

        private void OnGameLaunched(object sender, GameLaunchedEventArgs e)
        {
            _hasGmcm = Helper.ModRegistry.IsLoaded("spacechase0.GenericModConfigMenu");
            ApplyConfig();
            Monitor.Log($"SVPC-NX Switch Settings {CurrentVersion} ready (Docked={NativeBridge.TryIsDocked()}, GMCM={_hasGmcm}).", LogLevel.Info);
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

        private void OnRendered(object sender, RenderedEventArgs e)
        {
            if (!_config.ShowPerfOverlay) return;
            _fpsFrames++;
            if (_fpsWatch.ElapsedMilliseconds >= 500)
            {
                _currentFps = (int)Math.Round(_fpsFrames * 1000.0 / _fpsWatch.ElapsedMilliseconds);
                _fpsFrames = 0;
                _fpsWatch.Restart();
            }
            if (string.IsNullOrEmpty(_overlayText)) return;

            var b = e.SpriteBatch;
            Vector2 sz = Game1.smallFont.MeasureString(_overlayText) * 0.72f;
            var bg = new Rectangle(12, 12, (int)sz.X + 18, (int)sz.Y + 10);
            b.Draw(Game1.staminaRect, bg, Color.Black * 0.65f);
            b.DrawString(Game1.smallFont, _overlayText, new Vector2(21, 17), Color.LightYellow, 0f, Vector2.Zero, 0.72f, SpriteEffects.None, 1f);
        }

        protected override void Dispose(bool disposing)
        {
            _lastCpuBoost = null;
            NativeBridge.TrySetCpuBoost(false);
            base.Dispose(disposing);
        }
    }
}