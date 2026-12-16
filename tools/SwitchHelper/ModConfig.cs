namespace SvpcSwitchHelper
{
    public sealed class ModConfig
    {
        public bool EnableOnScreenKeyboard { get; set; } = true;
        public bool AutoCpuBoost { get; set; } = true;
        public bool ShowPerfOverlay { get; set; } = false;
        public bool Force720pDocked { get; set; } = false;
        public bool SwapAB { get; set; } = false;
    }
}