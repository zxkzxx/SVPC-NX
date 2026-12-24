using System;
using System.Runtime.CompilerServices;

namespace SvpcSwitchHelper
{
    internal static class NativeBridge
    {
        private static bool _available = true;

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern string ShowKeyboard(string header, string initial, int maxLen);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void SetCpuBoost(int enable);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern int IsDocked();

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void SetForce720p(int enable);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void SetSwapAB(int enable);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern long GetNativeTotal();

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern long GetNativeUsed();

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern long GetNativeLive();

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern long GetNativeFree();

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern long GetMonoTotal();

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern long GetJitTotal();

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern long GetJitUsed();

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern int HasInternet();

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern string HttpGetText(string url);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern int HttpDownloadFile(string url, string destPath);

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern long GetDownloadNow();

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern long GetDownloadTotal();

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void CancelDownload();

        [MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void RestartApp();

        public static string TryShowKeyboard(string header, string initial, int maxLen)
        {
            if (!_available) return null;
            try { return ShowKeyboard(header, initial, maxLen); }
            catch (MissingMethodException) { _available = false; return null; }
            catch { return null; }
        }

        public static void TrySetCpuBoost(bool enable)
        {
            if (!_available) return;
            try { SetCpuBoost(enable ? 1 : 0); }
            catch (MissingMethodException) { _available = false; }
            catch { }
        }

        public static bool TryIsDocked()
        {
            if (!_available) return false;
            try { return IsDocked() != 0; }
            catch (MissingMethodException) { _available = false; return false; }
            catch { return false; }
        }

        public static void TrySetForce720p(bool enable)
        {
            if (!_available) return;
            try { SetForce720p(enable ? 1 : 0); }
            catch (MissingMethodException) { _available = false; }
            catch { }
        }

        public static void TrySetSwapAB(bool enable)
        {
            if (!_available) return;
            try { SetSwapAB(enable ? 1 : 0); }
            catch (MissingMethodException) { _available = false; }
            catch { }
        }

        public static (long natUsed, long natTot, long monoTot, long jitUsed, long jitTot) TryGetMemStats()
        {
            if (!_available) return (0, 0, 0, 0, 0);
            try { return (GetNativeUsed(), GetNativeTotal(), GetMonoTotal(), GetJitUsed(), GetJitTotal()); }
            catch (MissingMethodException) { _available = false; return (0, 0, 0, 0, 0); }
            catch { return (0, 0, 0, 0, 0); }
        }

        public static bool TryHasInternet()
        {
            if (!_available) return false;
            try { return HasInternet() != 0; }
            catch { return false; }
        }

        public static string TryHttpGetText(string url)
        {
            if (!_available) return null;
            try { return HttpGetText(url); }
            catch { return null; }
        }

        public static int TryHttpDownloadFile(string url, string destPath)
        {
            if (!_available) return 0;
            try { return HttpDownloadFile(url, destPath); }
            catch { return 0; }
        }

        public static (long now, long total) TryGetDownloadProgress()
        {
            if (!_available) return (0, 0);
            try { return (GetDownloadNow(), GetDownloadTotal()); }
            catch { return (0, 0); }
        }

        public static void TryCancelDownload()
        {
            if (!_available) return;
            try { CancelDownload(); }
            catch { }
        }

        public static void TryRestartApp()
        {
            if (!_available) return;
            try { RestartApp(); }
            catch { }
        }

        public static (long brk, long cap, long live, long free) TryGetNativeMallocInfo()
        {
            try { return (GetNativeUsed(), GetNativeTotal(), GetNativeLive(), GetNativeFree()); }
            catch { return (-1, -1, -1, -1); }
        }    }
}