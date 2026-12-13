using System;
using System.Reflection;

namespace SvpcSmapiBridge
{
    public static class PerfBridge
    {
        public static bool SkipWorldWatcher;
        public static bool SkipRendering;
        public static bool SkipRendered;
        public static uint RenderingMask;
        public static uint RenderedMask;

        private static int _worldTick;
        public static bool ShouldSkipWorldTick() => SkipWorldWatcher || ((++_worldTick % 10) != 0);

        private static bool _gameHooked;
        private static int _hookTries;

        public static void EnsureGameRunnerHooked()
        {
            if (_gameHooked || _hookTries > 300) return;
            _hookTries++;
            if (_hookTries <= 5) return;
            try
            {
                var grType = Type.GetType("StardewValley.GameRunner, Stardew Valley");
                var f = grType?.GetField("instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                var inst = f?.GetValue(null);
                if (inst == null) return;
                var prop = inst.GetType().GetProperty("MaxElapsedTime", BindingFlags.Public | BindingFlags.Instance);
                if (prop != null && prop.CanWrite) prop.SetValue(inst, TimeSpan.FromMilliseconds(34));
                _gameHooked = true;
            }
            catch { }
        }
    }
}