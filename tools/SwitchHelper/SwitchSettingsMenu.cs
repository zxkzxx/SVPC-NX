using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using StardewModdingAPI;
using StardewValley;
using StardewValley.BellsAndWhistles;
using StardewValley.Menus;

namespace SvpcSwitchHelper
{
    internal sealed class SwitchSettingsMenu : IClickableMenu
    {
        private sealed class MenuItem
        {
            public string Label;
            public Func<bool> Getter;
            public Action<bool> Setter;
            public Action OnAction;
            public bool IsSwapAB;
            public bool IsAction => OnAction != null;
        }

        private const int VisibleRows = 5;
        private const int DoneButtonId = 200;
        private const int FallbackCloseId = 300;
        private const float CheckboxScale = 5f;

        private readonly ModConfig _config;
        private readonly Action _onSaveAndApply;
        private readonly IClickableMenu _returnToGameMenu;
        private readonly bool _fromTitleMenu;
        private readonly IMonitor _monitor;
        private readonly List<MenuItem> _items = new();
        private readonly ClickableComponent[] _slots = new ClickableComponent[VisibleRows];

        private ClickableComponent _doneButton;
        private ClickableTextureComponent _upArrow;
        private ClickableTextureComponent _downArrow;
        private ClickableTextureComponent _scrollThumb;
        private Rectangle _scrollTrack;

        private int _scrollOffset;
        private int MaxScroll => Math.Max(0, _items.Count - VisibleRows);

        private string _statusLine = "";
        private int _hoverId = -1;
        private int _guardTicks = 2;
        private int _closeGuardTicks;
        private int _closeId = -1;

        public SwitchSettingsMenu(ModConfig config, Action onSaveAndApply, IClickableMenu returnToGameMenu, bool fromTitleMenu, IMonitor monitor)
            : base(0, 0, 800, 604, showUpperRightCloseButton: true)
        {
            _config = config;
            _onSaveAndApply = onSaveAndApply;
            _returnToGameMenu = returnToGameMenu;
            _fromTitleMenu = fromTitleMenu;
            _monitor = monitor;

            _items.Add(new MenuItem
            {
                Label = "On-Screen Keyboard",
                Getter = () => _config.EnableOnScreenKeyboard,
                Setter = v => _config.EnableOnScreenKeyboard = v
            });
            _items.Add(new MenuItem
            {
                Label = "Auto CPU Boost (Load / Save)",
                Getter = () => _config.AutoCpuBoost,
                Setter = v => _config.AutoCpuBoost = v
            });
            _items.Add(new MenuItem
            {
                Label = "Performance & RAM Overlay",
                Getter = () => _config.ShowPerfOverlay,
                Setter = v => _config.ShowPerfOverlay = v
            });
            _items.Add(new MenuItem
            {
                Label = "Force 720p When Docked",
                Getter = () => _config.Force720pDocked,
                Setter = v => _config.Force720pDocked = v
            });
            _items.Add(new MenuItem
            {
                Label = "Swap A / B Buttons",
                Getter = () => _config.SwapAB,
                Setter = v => _config.SwapAB = v,
                IsSwapAB = true
            });
            _items.Add(new MenuItem
            {
                Label = "Check for Update",
                OnAction = OpenUpdater
            });

            RefreshStatus();
            RebuildLayout();
        }

        private void OpenUpdater()
        {
            Game1.playSound("bigSelect");
            var dlg = new UpdateDialogMenu(this, _fromTitleMenu, _monitor);
            if (_fromTitleMenu && Game1.activeClickableMenu is TitleMenu)
                TitleMenu.subMenu = dlg;
            else
                Game1.activeClickableMenu = dlg;
        }

        private void RefreshStatus()
        {
            bool docked = NativeBridge.TryIsDocked();
            string mode = docked
                ? (_config.Force720pDocked ? "Docked (720p)" : "Docked (1080p)")
                : "Handheld (720p)";
            var m = NativeBridge.TryGetMemStats();
            long monoUsed = GC.GetTotalMemory(false) / (1024 * 1024);
            long monoTot = m.monoTot / (1024 * 1024);
            long natUsed = m.natUsed / (1024 * 1024);
            long natTot = m.natTot / (1024 * 1024);
            long jitUsed = m.jitUsed / (1024 * 1024);
            long jitTot = m.jitTot / (1024 * 1024);
            _statusLine = $"SVPC-NX {ModEntry.CurrentVersion}  |  {mode}  |  RAM M:{monoUsed}/{monoTot}  N:{natUsed}/{natTot}  JIT:{jitUsed}/{jitTot} MB";
        }

        private void RebuildLayout()
        {
            int prevSnapId = currentlySnappedComponent?.myID ?? -1;
            xPositionOnScreen = Math.Max(16, (Game1.uiViewport.Width - width) / 2);
            yPositionOnScreen = Math.Max(16, (Game1.uiViewport.Height - height) / 2);

            initializeUpperRightCloseButton();
            _closeId = -1;
            if (upperRightCloseButton != null)
            {
                upperRightCloseButton.bounds.X = xPositionOnScreen + width - 44;
                upperRightCloseButton.bounds.Y = yPositionOnScreen + 52;
                if (upperRightCloseButton.myID == ClickableComponent.ID_ignore || upperRightCloseButton.myID < 0)
                    upperRightCloseButton.myID = FallbackCloseId;
                _closeId = upperRightCloseButton.myID;
                upperRightCloseButton.upNeighborID = -1;
                upperRightCloseButton.rightNeighborID = -1;
                upperRightCloseButton.downNeighborID = 100;
                upperRightCloseButton.leftNeighborID = 100;
            }

            int startY = yPositionOnScreen + 136;
            int rowH = 68;
            for (int i = 0; i < VisibleRows; i++)
            {
                _slots[i] = new ClickableComponent(
                    new Rectangle(xPositionOnScreen + 48, startY + i * rowH, width - 96, 60),
                    $"slot_{i}")
                {
                    myID = 100 + i,
                    upNeighborID = (i == 0) ? _closeId : 100 + i - 1,
                    downNeighborID = (i == VisibleRows - 1) ? DoneButtonId : 100 + i + 1,
                    leftNeighborID = -1,
                    rightNeighborID = -1
                };
            }

            int btnW = 280;
            int btnH = 64;
            _doneButton = new ClickableComponent(
                new Rectangle(xPositionOnScreen + (width - btnW) / 2, yPositionOnScreen + 490, btnW, btnH),
                "done")
            {
                myID = DoneButtonId,
                upNeighborID = 100 + VisibleRows - 1,
                downNeighborID = -1,
                leftNeighborID = -1,
                rightNeighborID = -1
            };

            int sbX = xPositionOnScreen + width + 4;
            int sbTop = startY;
            int sbBottom = startY + (VisibleRows - 1) * rowH + 60;
            _upArrow = new ClickableTextureComponent(new Rectangle(sbX, sbTop, 44, 48), Game1.mouseCursors, new Rectangle(421, 459, 11, 12), 4f);
            _downArrow = new ClickableTextureComponent(new Rectangle(sbX, sbBottom - 48, 44, 48), Game1.mouseCursors, new Rectangle(421, 472, 11, 12), 4f);
            _scrollTrack = new Rectangle(sbX + 10, sbTop + 54, 24, (sbBottom - 48) - (sbTop + 54) - 6);
            _scrollThumb = new ClickableTextureComponent(new Rectangle(_scrollTrack.X, _scrollTrack.Y, 24, 40), Game1.mouseCursors, new Rectangle(435, 463, 6, 10), 4f);
            UpdateScrollThumb();

            populateClickableComponentList();
            allClickableComponents ??= new List<ClickableComponent>();
            if (upperRightCloseButton != null && !allClickableComponents.Contains(upperRightCloseButton))
                allClickableComponents.Add(upperRightCloseButton);
            foreach (var s in _slots)
                allClickableComponents.Add(s);
            allClickableComponents.Add(_doneButton);

            if (Game1.options.SnappyMenus)
            {
                if (prevSnapId >= 0)
                    setCurrentlySnappedComponentTo(prevSnapId);
                else
                    snapToDefaultClickableComponent();
            }
        }

        private void UpdateScrollThumb()
        {
            if (_scrollThumb == null || MaxScroll <= 0) return;
            int travel = Math.Max(1, _scrollTrack.Height - _scrollThumb.bounds.Height);
            _scrollThumb.bounds.Y = _scrollTrack.Y + (int)Math.Round(travel * (_scrollOffset / (float)MaxScroll));
        }

        private void ScrollBy(int delta)
        {
            int next = Math.Max(0, Math.Min(MaxScroll, _scrollOffset + delta));
            if (next != _scrollOffset)
            {
                _scrollOffset = next;
                UpdateScrollThumb();
                Game1.playSound("shwip");
            }
        }

        public override void snapToDefaultClickableComponent()
        {
            currentlySnappedComponent = _slots[0];
            snapCursorToCurrentSnappedComponent();
        }

        public override void setCurrentlySnappedComponentTo(int id)
        {
            currentlySnappedComponent = getComponentWithID(id) ?? _slots[0];
            snapCursorToCurrentSnappedComponent();
        }

        public override void applyMovementKey(int direction)
        {
            if (currentlySnappedComponent == null)
            {
                snapToDefaultClickableComponent();
                return;
            }

            int curId = currentlySnappedComponent.myID;
            if (direction == 0 && curId == 100 && _scrollOffset > 0)
            {
                ScrollBy(-1);
                return;
            }
            if (direction == 2 && curId == 100 + VisibleRows - 1 && _scrollOffset < MaxScroll)
            {
                ScrollBy(1);
                return;
            }

            int nextId = direction switch
            {
                0 => currentlySnappedComponent.upNeighborID,
                1 => currentlySnappedComponent.rightNeighborID,
                2 => currentlySnappedComponent.downNeighborID,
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

        public override void receiveScrollWheelAction(int direction)
        {
            base.receiveScrollWheelAction(direction);
            if (direction > 0) ScrollBy(-1);
            else if (direction < 0) ScrollBy(1);
        }

        public override void update(GameTime time)
        {
            base.update(time);
            if (_guardTicks > 0) _guardTicks--;
            if (_closeGuardTicks > 0) _closeGuardTicks--;
        }

        public override void gameWindowSizeChanged(Rectangle oldBounds, Rectangle newBounds)
        {
            RebuildLayout();
        }

        private void SaveAndClose()
        {
            _onSaveAndApply?.Invoke();
            Game1.playSound("bigDeSelect");
            if (_fromTitleMenu && Game1.activeClickableMenu is TitleMenu tm)
            {
                TitleMenu.subMenu = null;
                if (Game1.options.SnappyMenus)
                {
                    if (tm.getComponentWithID(ModEntry.SvpcTitleBtnId) != null)
                        tm.setCurrentlySnappedComponentTo(ModEntry.SvpcTitleBtnId);
                    else
                        tm.snapToDefaultClickableComponent();
                }
            }
            else if (_returnToGameMenu != null)
            {
                Game1.activeClickableMenu = _returnToGameMenu;
                if (Game1.options.SnappyMenus)
                    _returnToGameMenu.snapToDefaultClickableComponent();
            }
            else
            {
                exitThisMenu(false);
            }
        }

        public override void receiveLeftClick(int x, int y, bool playSound = true)
        {
            if (_guardTicks > 0)
                return;

            if (upperRightCloseButton != null && upperRightCloseButton.containsPoint(x, y))
            {
                SaveAndClose();
                return;
            }
            if (MaxScroll > 0)
            {
                if (_upArrow != null && _upArrow.containsPoint(x, y)) { ScrollBy(-1); return; }
                if (_downArrow != null && _downArrow.containsPoint(x, y)) { ScrollBy(1); return; }
            }

            for (int i = 0; i < VisibleRows; i++)
            {
                int idx = _scrollOffset + i;
                if (idx >= _items.Count) break;
                if (_slots[i].containsPoint(x, y))
                {
                    var item = _items[idx];
                    if (item.IsAction)
                    {
                        item.OnAction();
                        return;
                    }
                    item.Setter(!item.Getter());
                    _onSaveAndApply?.Invoke();
                    RefreshStatus();
                    if (item.IsSwapAB)
                        _closeGuardTicks = 15;
                    Game1.playSound("drumkit6");
                    return;
                }
            }

            if (_doneButton != null && _doneButton.containsPoint(x, y))
                SaveAndClose();
        }

        public override void receiveGamePadButton(Buttons b)
        {
            if (b == Buttons.B || b == Buttons.Start)
            {
                if (_closeGuardTicks > 0) return;
                SaveAndClose();
                return;
            }
            base.receiveGamePadButton(b);
        }

        public override void receiveKeyPress(Keys key)
        {
            if (key == Keys.Escape || Game1.options.doesInputListContain(Game1.options.menuButton, key))
            {
                if (_closeGuardTicks > 0) return;
                SaveAndClose();
                return;
            }
            base.receiveKeyPress(key);
        }

        public override void performHoverAction(int x, int y)
        {
            base.performHoverAction(x, y);
            _hoverId = -1;
            for (int i = 0; i < VisibleRows; i++)
            {
                if (_slots[i].containsPoint(x, y)) { _hoverId = _slots[i].myID; return; }
            }
            if (_doneButton != null && _doneButton.containsPoint(x, y))
                _hoverId = _doneButton.myID;
        }

        private static void DrawBorder(SpriteBatch b, Rectangle r, int t, Color c)
        {
            b.Draw(Game1.staminaRect, new Rectangle(r.X, r.Y, r.Width, t), c);
            b.Draw(Game1.staminaRect, new Rectangle(r.X, r.Bottom - t, r.Width, t), c);
            b.Draw(Game1.staminaRect, new Rectangle(r.X, r.Y, t, r.Height), c);
            b.Draw(Game1.staminaRect, new Rectangle(r.Right - t, r.Y, t, r.Height), c);
        }

        public override void draw(SpriteBatch b)
        {
            if (!Game1.options.showClearBackgrounds)
                b.Draw(Game1.fadeToBlackRect, Game1.graphics.GraphicsDevice.Viewport.Bounds, Color.Black * 0.55f);

            Game1.drawDialogueBox(xPositionOnScreen, yPositionOnScreen, width, height, false, true);
            SpriteText.drawStringWithScrollCenteredAt(b, "Switch Settings", xPositionOnScreen + width / 2, yPositionOnScreen);

            Vector2 stSize = Game1.smallFont.MeasureString(_statusLine);
            float stScale = Math.Min(0.85f, (width - 96f) / Math.Max(1f, stSize.X));
            float stX = xPositionOnScreen + (width - stSize.X * stScale) / 2f;
            b.DrawString(Game1.smallFont, _statusLine, new Vector2(stX, yPositionOnScreen + 104), Game1.textColor * 0.78f, 0f, Vector2.Zero, stScale, SpriteEffects.None, 0.9f);

            for (int i = 0; i < VisibleRows; i++)
            {
                int idx = _scrollOffset + i;
                if (idx >= _items.Count) break;

                var item = _items[idx];
                var slot = _slots[i];
                var rect = slot.bounds;
                bool snapped = Game1.options.SnappyMenus && currentlySnappedComponent != null && currentlySnappedComponent.myID == slot.myID;
                bool hovered = snapped || (_hoverId == slot.myID);

                if (item.IsAction)
                {
                    int bw = 380;
                    int bh = 58;
                    int bx = rect.X + (rect.Width - bw) / 2;
                    int by = rect.Y + (rect.Height - bh) / 2;
                    drawTextureBox(b, Game1.menuTexture, new Rectangle(0, 256, 60, 60),
                        bx, by, bw, bh, hovered ? Color.Wheat : Color.White, 1f, drawShadow: true);
                    Vector2 ls = Game1.dialogueFont.MeasureString(item.Label);
                    float scale = Math.Min(1f, (bw - 36f) / Math.Max(1f, ls.X));
                    Utility.drawTextWithShadow(b, item.Label, Game1.dialogueFont,
                        new Vector2(bx + (bw - ls.X * scale) / 2f, by + (bh - ls.Y * scale) / 2f + 2f),
                        Game1.textColor, scale);
                }
                else
                {
                    if (hovered)
                    {
                        b.Draw(Game1.staminaRect, rect, Color.Wheat * 0.72f);
                        DrawBorder(b, rect, 2, Color.SaddleBrown * 0.65f);
                    }

                    Rectangle cbSrc = item.Getter() ? OptionsCheckbox.sourceRectChecked : OptionsCheckbox.sourceRectUnchecked;
                    int cbW = (int)(cbSrc.Width * CheckboxScale);
                    int cbH = (int)(cbSrc.Height * CheckboxScale);
                    int cbX = rect.X + 18;
                    int cbY = rect.Y + (rect.Height - cbH) / 2;
                    b.Draw(Game1.mouseCursors, new Vector2(cbX, cbY), cbSrc, Color.White, 0f, Vector2.Zero, CheckboxScale, SpriteEffects.None, 0.9f);

                    float textX = cbX + cbW + 18;
                    float maxTextW = rect.Right - textX - 18;
                    Vector2 ls = Game1.dialogueFont.MeasureString(item.Label);
                    float labelScale = Math.Min(1f, maxTextW / Math.Max(1f, ls.X));
                    float textY = rect.Y + (rect.Height - ls.Y * labelScale) / 2f + 2f;
                    Utility.drawTextWithShadow(b, item.Label, Game1.dialogueFont, new Vector2(textX, textY), Game1.textColor, labelScale);
                }
            }

            if (MaxScroll > 0)
            {
                drawTextureBox(b, Game1.mouseCursors, new Rectangle(403, 383, 6, 6),
                    _scrollTrack.X, _scrollTrack.Y, _scrollTrack.Width, _scrollTrack.Height, Color.White, 4f, drawShadow: false);
                _upArrow.draw(b, _scrollOffset > 0 ? Color.White : Color.White * 0.45f, 0.9f);
                _downArrow.draw(b, _scrollOffset < MaxScroll ? Color.White : Color.White * 0.45f, 0.9f);
                _scrollThumb.draw(b);
            }

            bool doneHov = (_hoverId == DoneButtonId) || (Game1.options.SnappyMenus && currentlySnappedComponent != null && currentlySnappedComponent.myID == DoneButtonId);
            drawTextureBox(b, Game1.menuTexture, new Rectangle(0, 256, 60, 60),
                _doneButton.bounds.X, _doneButton.bounds.Y, _doneButton.bounds.Width, _doneButton.bounds.Height,
                doneHov ? Color.Wheat : Color.White, 1f, drawShadow: true);
            string doneTxt = "Save & Close";
            Vector2 ds = Game1.dialogueFont.MeasureString(doneTxt);
            float dScale = Math.Min(1f, (_doneButton.bounds.Width - 36f) / Math.Max(1f, ds.X));
            Utility.drawTextWithShadow(b, doneTxt, Game1.dialogueFont,
                new Vector2(_doneButton.bounds.X + (_doneButton.bounds.Width - ds.X * dScale) / 2f, _doneButton.bounds.Y + (_doneButton.bounds.Height - ds.Y * dScale) / 2f + 2f),
                Game1.textColor, dScale);

            upperRightCloseButton?.draw(b);
            drawMouse(b);
        }
    }

    internal sealed class SvpcOptionsButton : OptionsButton
    {
        public SvpcOptionsButton(string label, Action action) : base(label, action) { }
    }
}