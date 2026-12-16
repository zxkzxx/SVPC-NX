using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Menus;

namespace SvpcSwitchHelper
{
    internal sealed class UpdateDialogMenu : IClickableMenu
    {
        private enum State
        {
            Checking,
            NoInternet,
            UpToDate,
            UpdateAvailable,
            Downloading,
            Extracting,
            Complete,
            Error
        }

        private const string ReleaseApiUrl = "https://api.github.com/repos/zxkzxx/SVPC-NX/releases/latest";
        private const string TempZipPath = "/switch/SVPC-NX/.svpc_update.zip.tmp";

        private readonly IClickableMenu _returnMenu;
        private readonly bool _fromTitleMenu;
        private readonly IMonitor _monitor;
        private readonly object _sync = new();

        private State _state = State.Checking;
        private State? _pendingState;
        private volatile bool _cancelled;

        private string _foundVersion = "";
        private string _foundUrl = "";
        private long _foundSize;
        private string _errorDetail = "";

        private long _dlNow;
        private long _dlTotal;
        private long _lastSampleBytes;
        private readonly Stopwatch _speedWatch = Stopwatch.StartNew();
        private double _speedBps;
        private float _animTime;

        private int _extractDone;
        private int _extractTotal;

        private ClickableComponent _btnPrimary;
        private ClickableComponent _btnSecondary;
        private int _hoverId = -1;
        private int _btnGuardTicks = 6;

        public UpdateDialogMenu(IClickableMenu parentMenu, bool fromTitleMenu, IMonitor monitor)
            : base(0, 0, 740, 400, showUpperRightCloseButton: false)
        {
            _returnMenu = parentMenu;
            _fromTitleMenu = fromTitleMenu;
            _monitor = monitor;

            RebuildLayout();
            StartCheck();
        }

        private void RebuildLayout()
        {
            xPositionOnScreen = Math.Max(16, (Game1.uiViewport.Width - width) / 2);
            yPositionOnScreen = Math.Max(16, (Game1.uiViewport.Height - height) / 2);
            RebuildButtons();
        }

        private void RebuildButtons()
        {
            _btnPrimary = null;
            _btnSecondary = null;
            allClickableComponents = new List<ClickableComponent>();

            int btnY = yPositionOnScreen + 276;
            if (_state == State.UpdateAvailable)
            {
                int bw = 190;
                int bh = 62;
                int gap = 36;
                int startX = xPositionOnScreen + (width - (bw * 2 + gap)) / 2;
                _btnPrimary = new ClickableComponent(new Rectangle(startX, btnY, bw, bh), "yes")
                {
                    myID = 1,
                    rightNeighborID = 2,
                    leftNeighborID = -1
                };
                _btnSecondary = new ClickableComponent(new Rectangle(startX + bw + gap, btnY, bw, bh), "no")
                {
                    myID = 2,
                    leftNeighborID = 1,
                    rightNeighborID = -1
                };
                allClickableComponents.Add(_btnPrimary);
                allClickableComponents.Add(_btnSecondary);
            }
            else if (_state == State.NoInternet || _state == State.UpToDate || _state == State.Error || _state == State.Complete)
            {
                int bw = 240;
                int bh = 62;
                string name = _state == State.Complete ? "restart" : "ok";
                _btnPrimary = new ClickableComponent(new Rectangle(xPositionOnScreen + (width - bw) / 2, btnY, bw, bh), name)
                {
                    myID = 1,
                    leftNeighborID = -1,
                    rightNeighborID = -1
                };
                allClickableComponents.Add(_btnPrimary);
            }

            if (Game1.options.SnappyMenus)
                snapToDefaultClickableComponent();
        }

        private void QueueState(State st, string errDetail = null)
        {
            lock (_sync)
            {
                if (errDetail != null) _errorDetail = errDetail;
                _pendingState = st;
            }
        }

        private void StartCheck()
        {
            _state = State.Checking;
            RebuildButtons();

            var t = new Thread(() =>
            {
                try
                {
                    if (!NativeBridge.TryHasInternet())
                    {
                        QueueState(State.NoInternet);
                        return;
                    }

                    string json = NativeBridge.TryHttpGetText(ReleaseApiUrl);
                    if (_cancelled) return;

                    if (string.IsNullOrEmpty(json))
                    {
                        if (!NativeBridge.TryHasInternet())
                            QueueState(State.NoInternet);
                        else
                            QueueState(State.Error, "Could not reach update server.");
                        return;
                    }

                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;
                    string tag = root.TryGetProperty("tag_name", out var tagEl) ? (tagEl.GetString() ?? "") : "";
                    string cleanVer = tag.Trim().TrimStart('v', 'V');

                    string assetUrl = null;
                    long assetSize = 0;
                    if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var a in assets.EnumerateArray())
                        {
                            string aname = a.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                            string dl = a.TryGetProperty("browser_download_url", out var uEl) ? (uEl.GetString() ?? "") : "";
                            long sz = a.TryGetProperty("size", out var sEl) ? sEl.GetInt64() : 0;
                            if (!aname.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(dl))
                                continue;
                            assetUrl = dl;
                            assetSize = sz;
                            if (aname.StartsWith("SVPC-NX", StringComparison.OrdinalIgnoreCase))
                                break;
                        }
                    }

                    if (!IsNewerVersion(ModEntry.CurrentVersion, cleanVer) || string.IsNullOrEmpty(assetUrl))
                    {
                        QueueState(State.UpToDate);
                        return;
                    }

                    lock (_sync)
                    {
                        _foundVersion = cleanVer;
                        _foundUrl = assetUrl;
                        _foundSize = assetSize;
                    }
                    QueueState(State.UpdateAvailable);
                }
                catch (Exception ex)
                {
                    _monitor?.Log($"Update check failed: {ex.Message}", LogLevel.Warn);
                    QueueState(State.Error, "Could not check for updates.");
                }
            })
            {
                IsBackground = true,
                Name = "SVPC-UpdateCheck"
            };
            t.Start();
        }

        private void StartDownloadAndExtract()
        {
            string url;
            long expectedSize;
            lock (_sync)
            {
                url = _foundUrl;
                expectedSize = _foundSize;
                _dlNow = 0;
                _dlTotal = expectedSize;
                _lastSampleBytes = 0;
                _speedBps = 0;
                _extractDone = 0;
                _extractTotal = 0;
            }
            _speedWatch.Restart();
            _state = State.Downloading;
            RebuildButtons();

            var t = new Thread(() =>
            {
                bool boosted = false;
                try
                {
                    if (!NativeBridge.TryHasInternet())
                    {
                        QueueState(State.NoInternet);
                        return;
                    }

                    int rc = NativeBridge.TryHttpDownloadFile(url, TempZipPath);
                    if (_cancelled || rc == -2)
                    {
                        TryDelete(TempZipPath);
                        return;
                    }
                    if (rc != 1 || !File.Exists(TempZipPath))
                    {
                        TryDelete(TempZipPath);
                        if (!NativeBridge.TryHasInternet())
                            QueueState(State.NoInternet);
                        else
                            QueueState(State.Error, "Download failed.");
                        return;
                    }

                    QueueState(State.Extracting);
                    NativeBridge.TrySetCpuBoost(true);
                    boosted = true;

                    ExtractArchive(TempZipPath);
                    TryDelete(TempZipPath);
                    QueueState(State.Complete);
                }
                catch (Exception ex)
                {
                    TryDelete(TempZipPath);
                    _monitor?.Log($"Update install failed: {ex.Message}", LogLevel.Error);
                    QueueState(State.Error, "Failed to install update.");
                }
                finally
                {
                    if (boosted)
                        NativeBridge.TrySetCpuBoost(false);
                }
            })
            {
                IsBackground = true,
                Name = "SVPC-UpdateInstall"
            };
            t.Start();
        }

        private void ExtractArchive(string zipPath)
        {
            using var archive = ZipFile.OpenRead(zipPath);
            var files = archive.Entries
                .Where(e => !string.IsNullOrEmpty(e.Name))
                .ToList();

            string stripPrefix = "";
            if (files.Count > 0)
            {
                string firstNorm = files[0].FullName.Replace('\\', '/').TrimStart('/');
                int slash = firstNorm.IndexOf('/');
                if (slash > 0)
                {
                    string cand = firstNorm.Substring(0, slash + 1);
                    if (!cand.Equals("switch/", StringComparison.OrdinalIgnoreCase)
                        && !cand.Equals("mono/", StringComparison.OrdinalIgnoreCase)
                        && files.All(e => e.FullName.Replace('\\', '/').TrimStart('/').StartsWith(cand, StringComparison.Ordinal))
                        && files.Any(e => e.FullName.Replace('\\', '/').TrimStart('/').StartsWith(cand + "switch/", StringComparison.OrdinalIgnoreCase)))
                    {
                        stripPrefix = cand;
                    }
                }
            }

            lock (_sync)
            {
                _extractDone = 0;
                _extractTotal = files.Count;
            }

            int done = 0;
            foreach (var entry in files)
            {
                string rel = entry.FullName.Replace('\\', '/').TrimStart('/');
                if (stripPrefix.Length > 0 && rel.StartsWith(stripPrefix, StringComparison.Ordinal))
                    rel = rel.Substring(stripPrefix.Length);

                if (string.IsNullOrEmpty(rel) || rel.Split('/').Any(seg => seg == ".."))
                {
                    done++;
                    lock (_sync) { _extractDone = done; }
                    continue;
                }

                string dest = "/" + rel;
                bool isUserConfig =
                    rel.Equals("switch/SVPC-NX/Mods/SVPC-NX.SwitchHelper/config.json", StringComparison.OrdinalIgnoreCase) ||
                    rel.Equals("switch/SVPC-NX/smapi-internal/config.user.json", StringComparison.OrdinalIgnoreCase);

                if (!(isUserConfig && File.Exists(dest)))
                {
                    string dir = Path.GetDirectoryName(dest);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);

                    string tmp = dest + ".svpc_new";
                    TryDelete(tmp);
                    entry.ExtractToFile(tmp, overwrite: false);
                    TryDelete(dest);
                    File.Move(tmp, dest);
                }

                done++;
                lock (_sync) { _extractDone = done; }
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch { }
        }

        private static bool IsNewerVersion(string current, string candidate)
        {
            var c = ParseVer(current);
            var n = ParseVer(candidate);
            return c != null && n != null && n > c;
        }

        private static Version ParseVer(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = s.Trim().TrimStart('v', 'V');
            int dash = s.IndexOf('-');
            if (dash > 0) s = s.Substring(0, dash);
            int plus = s.IndexOf('+');
            if (plus > 0) s = s.Substring(0, plus);
            string[] parts = s.Split('.');
            if (parts.Length < 2) return null;
            if (!int.TryParse(parts[0], out int maj)) return null;
            if (!int.TryParse(parts[1], out int min)) return null;
            int pat = (parts.Length >= 3 && int.TryParse(parts[2], out int p)) ? p : 0;
            return new Version(maj, min, pat);
        }

        private static string FormatSize(long bytes)
        {
            if (bytes < 0) return "?";
            if (bytes < 1024 * 1024)
                return $"{Math.Max(0, bytes / 1024.0):0} KB";
            return $"{bytes / (1024.0 * 1024.0):0.0} MB";
        }

        private static string FormatSpeed(double bytesPerSec)
        {
            if (bytesPerSec < 1024.0 * 1024.0)
                return $"{Math.Max(0, bytesPerSec / 1024.0):0} KB/s";
            return $"{bytesPerSec / (1024.0 * 1024.0):0.0} MB/s";
        }

        public override void update(GameTime time)
        {
            base.update(time);
            _animTime += (float)time.ElapsedGameTime.TotalSeconds;
            if (_btnGuardTicks > 0) _btnGuardTicks--;

            State? next = null;
            lock (_sync)
            {
                if (_pendingState.HasValue)
                {
                    next = _pendingState;
                    _pendingState = null;
                }
            }
            if (next.HasValue)
            {
                _state = next.Value;
                _btnGuardTicks = 8;
                RebuildButtons();
            }

            if (_state == State.Downloading)
            {
                var p = NativeBridge.TryGetDownloadProgress();
                _dlNow = p.now;
                if (p.total > 0) _dlTotal = p.total;

                double elapsed = _speedWatch.Elapsed.TotalSeconds;
                if (elapsed >= 0.5)
                {
                    double instant = Math.Max(0, (_dlNow - _lastSampleBytes) / elapsed);
                    _speedBps = _speedBps <= 0 ? instant : (_speedBps * 0.65 + instant * 0.35);
                    _lastSampleBytes = _dlNow;
                    _speedWatch.Restart();
                }
            }
        }

        public override void snapToDefaultClickableComponent()
        {
            if (_btnPrimary != null)
            {
                currentlySnappedComponent = _btnPrimary;
                snapCursorToCurrentSnappedComponent();
            }
            else
            {
                currentlySnappedComponent = null;
            }
        }

        public override void setCurrentlySnappedComponentTo(int id)
        {
            currentlySnappedComponent = getComponentWithID(id) ?? _btnPrimary;
            if (currentlySnappedComponent != null)
                snapCursorToCurrentSnappedComponent();
        }

        public override void applyMovementKey(int direction)
        {
            if (currentlySnappedComponent == null)
            {
                snapToDefaultClickableComponent();
                return;
            }
            int nextId = direction switch
            {
                1 => currentlySnappedComponent.rightNeighborID,
                3 => currentlySnappedComponent.leftNeighborID,
                _ => -1
            };
            if (nextId >= 0)
            {
                var next = getComponentWithID(nextId);
                if (next != null)
                {
                    currentlySnappedComponent = next;
                    snapCursorToCurrentSnappedComponent();
                    Game1.playSound("shiny4");
                }
            }
        }

        public override void gameWindowSizeChanged(Rectangle oldBounds, Rectangle newBounds)
        {
            RebuildLayout();
        }

        private void CloseToParent()
        {
            _cancelled = true;
            if (_state == State.Downloading)
                NativeBridge.TryCancelDownload();
            Game1.playSound("bigDeSelect");
            if (_fromTitleMenu && Game1.activeClickableMenu is TitleMenu)
                TitleMenu.subMenu = _returnMenu;
            else
                Game1.activeClickableMenu = _returnMenu;
            if (Game1.options.SnappyMenus)
                _returnMenu?.snapCursorToCurrentSnappedComponent();
        }

        private void ActivateButton(int id)
        {
            if (_btnGuardTicks > 0) return;

            if (_state == State.UpdateAvailable)
            {
                if (id == 1)
                {
                    Game1.playSound("bigSelect");
                    StartDownloadAndExtract();
                }
                else if (id == 2)
                {
                    CloseToParent();
                }
            }
            else if (_state == State.Complete && id == 1)
            {
                Game1.playSound("bigSelect");
                NativeBridge.TryRestartApp();
            }
            else if ((_state == State.NoInternet || _state == State.UpToDate || _state == State.Error) && id == 1)
            {
                CloseToParent();
            }
        }

        public override void receiveLeftClick(int x, int y, bool playSound = true)
        {
            if (_btnPrimary != null && _btnPrimary.containsPoint(x, y))
                ActivateButton(1);
            else if (_btnSecondary != null && _btnSecondary.containsPoint(x, y))
                ActivateButton(2);
        }

        public override void receiveGamePadButton(Buttons b)
        {
            if (b == Buttons.B || b == Buttons.Start)
            {
                if (_state == State.Extracting || _state == State.Complete)
                    return;
                CloseToParent();
                return;
            }
            base.receiveGamePadButton(b);
        }

        public override void receiveKeyPress(Keys key)
        {
            if (key == Keys.Escape || Game1.options.doesInputListContain(Game1.options.menuButton, key))
            {
                if (_state == State.Extracting || _state == State.Complete)
                    return;
                CloseToParent();
                return;
            }
            base.receiveKeyPress(key);
        }

        public override void performHoverAction(int x, int y)
        {
            base.performHoverAction(x, y);
            _hoverId = -1;
            if (_btnPrimary != null && _btnPrimary.containsPoint(x, y)) _hoverId = 1;
            else if (_btnSecondary != null && _btnSecondary.containsPoint(x, y)) _hoverId = 2;
        }

        private void DrawCenteredText(SpriteBatch b, SpriteFont font, string text, float centerY, Color color, float maxScale = 1f)
        {
            if (string.IsNullOrEmpty(text)) return;
            Vector2 sz = font.MeasureString(text);
            float maxW = width - 112f;
            float scale = Math.Min(maxScale, maxW / Math.Max(1f, sz.X));
            Vector2 pos = new Vector2(xPositionOnScreen + (width - sz.X * scale) / 2f, centerY - (sz.Y * scale) / 2f);
            Utility.drawTextWithShadow(b, text, font, pos, color, scale);
        }

        private void DrawButton(SpriteBatch b, ClickableComponent btn, string label)
        {
            if (btn == null) return;
            bool snapped = Game1.options.SnappyMenus && currentlySnappedComponent != null && currentlySnappedComponent.myID == btn.myID;
            bool hov = snapped || (_hoverId == btn.myID);
            drawTextureBox(b, Game1.menuTexture, new Rectangle(0, 256, 60, 60),
                btn.bounds.X, btn.bounds.Y, btn.bounds.Width, btn.bounds.Height,
                hov ? Color.Wheat : Color.White, 1f, drawShadow: true);
            Vector2 ds = Game1.dialogueFont.MeasureString(label);
            float scale = Math.Min(1f, (btn.bounds.Width - 36f) / Math.Max(1f, ds.X));
            Utility.drawTextWithShadow(b, label, Game1.dialogueFont,
                new Vector2(btn.bounds.X + (btn.bounds.Width - ds.X * scale) / 2f, btn.bounds.Y + (btn.bounds.Height - ds.Y * scale) / 2f + 2f),
                Game1.textColor, scale);
        }

        private void DrawProgressBar(SpriteBatch b, float yTop, float? ratio)
        {
            int barW = 540;
            int barH = 34;
            int barX = xPositionOnScreen + (width - barW) / 2;
            int barY = (int)yTop;

            var outer = new Rectangle(barX, barY, barW, barH);
            b.Draw(Game1.staminaRect, outer, new Color(92, 50, 22));
            var inner = new Rectangle(barX + 4, barY + 4, barW - 8, barH - 8);
            b.Draw(Game1.staminaRect, inner, new Color(64, 38, 18) * 0.7f);

            if (ratio.HasValue)
            {
                float r = Math.Max(0f, Math.Min(1f, ratio.Value));
                int fw = (int)Math.Round(inner.Width * r);
                if (fw > 0)
                {
                    b.Draw(Game1.staminaRect, new Rectangle(inner.X, inner.Y, fw, inner.Height), new Color(102, 187, 68));
                    b.Draw(Game1.staminaRect, new Rectangle(inner.X, inner.Y, fw, 6), new Color(152, 228, 108));
                }
            }
            else
            {
                int segW = inner.Width / 4;
                float t = (float)((Math.Sin(_animTime * 3.0) + 1.0) * 0.5);
                int fx = inner.X + (int)Math.Round((inner.Width - segW) * t);
                b.Draw(Game1.staminaRect, new Rectangle(fx, inner.Y, segW, inner.Height), new Color(102, 187, 68));
                b.Draw(Game1.staminaRect, new Rectangle(fx, inner.Y, segW, 6), new Color(152, 228, 108));
            }
        }

        public override void draw(SpriteBatch b)
        {
            if (!Game1.options.showClearBackgrounds)
                b.Draw(Game1.fadeToBlackRect, Game1.graphics.GraphicsDevice.Viewport.Bounds, Color.Black * 0.6f);

            Game1.drawDialogueBox(xPositionOnScreen, yPositionOnScreen, width, height, false, true);

            string ver, err;
            int exDone, exTot;
            lock (_sync)
            {
                ver = _foundVersion;
                err = _errorDetail;
                exDone = _extractDone;
                exTot = _extractTotal;
            }

            float centerY = yPositionOnScreen + 232f;
            switch (_state)
            {
                case State.Checking:
                    DrawCenteredText(b, Game1.dialogueFont, "Checking...", centerY - 26f, Game1.textColor);
                    DrawCenteredText(b, Game1.dialogueFont, "Please wait.", centerY + 26f, Game1.textColor);
                    break;

                case State.NoInternet:
                    DrawCenteredText(b, Game1.dialogueFont, "No internet available.", yPositionOnScreen + 162f, Game1.textColor);
                    DrawCenteredText(b, Game1.dialogueFont, "Check your Wi-Fi connection.", yPositionOnScreen + 214f, Game1.textColor);
                    DrawButton(b, _btnPrimary, "OK");
                    break;

                case State.UpToDate:
                    DrawCenteredText(b, Game1.dialogueFont, "Your game is up to date.", yPositionOnScreen + 188f, Game1.textColor);
                    DrawButton(b, _btnPrimary, "OK");
                    break;

                case State.UpdateAvailable:
                    DrawCenteredText(b, Game1.dialogueFont, $"Update {ver} is available.", yPositionOnScreen + 162f, Game1.textColor);
                    DrawCenteredText(b, Game1.dialogueFont, "Do you wish to update?", yPositionOnScreen + 214f, Game1.textColor);
                    DrawButton(b, _btnPrimary, "Yes");
                    DrawButton(b, _btnSecondary, "No");
                    break;

                case State.Downloading:
                    DrawCenteredText(b, Game1.dialogueFont, "Downloading...", yPositionOnScreen + 160f, Game1.textColor);
                    DrawProgressBar(b, yPositionOnScreen + 216f, _dlTotal > 0 ? (_dlNow / (float)_dlTotal) : (float?)null);
                    string totStr = _dlTotal > 0 ? FormatSize(_dlTotal) : "?";
                    string dlLine = $"{FormatSpeed(_speedBps)} - {FormatSize(_dlNow)} / {totStr}";
                    DrawCenteredText(b, Game1.smallFont, dlLine, yPositionOnScreen + 280f, Game1.textColor, 1f);
                    break;

                case State.Extracting:
                    DrawCenteredText(b, Game1.dialogueFont, "Extracting...", yPositionOnScreen + 160f, Game1.textColor);
                    DrawProgressBar(b, yPositionOnScreen + 216f, exTot > 0 ? (exDone / (float)exTot) : (float?)null);
                    if (exTot > 0)
                        DrawCenteredText(b, Game1.smallFont, $"{exDone} / {exTot}", yPositionOnScreen + 280f, Game1.textColor, 1f);
                    break;

                case State.Complete:
                    DrawCenteredText(b, Game1.dialogueFont, "Update complete.", yPositionOnScreen + 162f, Game1.textColor);
                    DrawCenteredText(b, Game1.dialogueFont, "Restart the game to apply the update.", yPositionOnScreen + 214f, Game1.textColor);
                    DrawButton(b, _btnPrimary, "Restart");
                    break;

                case State.Error:
                    DrawCenteredText(b, Game1.dialogueFont, "Update failed.", yPositionOnScreen + 162f, Game1.textColor);
                    DrawCenteredText(b, Game1.dialogueFont, string.IsNullOrEmpty(err) ? "Please try again later." : err, yPositionOnScreen + 214f, Game1.textColor);
                    DrawButton(b, _btnPrimary, "OK");
                    break;
            }

            drawMouse(b);
        }
    }
}