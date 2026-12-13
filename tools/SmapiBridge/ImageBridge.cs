using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using StardewModdingAPI;

namespace SvpcSmapiBridge
{
    internal sealed class SimpleRawTextureData : IRawTextureData
    {
        public int Width { get; }
        public int Height { get; }
        public Color[] Data { get; }
        public SimpleRawTextureData(int w, int h, Color[] data) { Width = w; Height = h; Data = data; }
    }

    public static class ImageBridge
    {
        private const uint SDL_PIXELFORMAT_ABGR8888 = 0x16762004u;

        [DllImport("SDL2_image", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr IMG_Load([MarshalAs(UnmanagedType.LPUTF8Str)] string file);

        [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr SDL_ConvertSurfaceFormat(IntPtr src, uint pixelFormat, uint flags);

        [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl)]
        private static extern void SDL_FreeSurface(IntPtr surface);

        private static bool _nativeDisabled;
        private static MethodInfo _fromMemory;
        private static PropertyInfo _pWidth, _pHeight, _pData;
        private static object _rgbaEnum;

        private static void EnsureStbInit()
        {
            if (_fromMemory != null) return;
            var mgAsm = typeof(Color).Assembly;
            var imgRes = mgAsm.GetType("StbImageSharp.ImageResult", true);
            var ccEnum = mgAsm.GetType("StbImageSharp.ColorComponents", true);
            _rgbaEnum = Enum.Parse(ccEnum, "RedGreenBlueAlpha");
            const BindingFlags statFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            const BindingFlags instFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            _fromMemory = imgRes.GetMethod("FromMemory", statFlags, null, new[] { typeof(byte[]), ccEnum }, null)
                ?? throw new MissingMethodException("StbImageSharp.ImageResult.FromMemory(byte[], ColorComponents) not found");
            _pWidth  = imgRes.GetProperty("Width", instFlags);
            _pHeight = imgRes.GetProperty("Height", instFlags);
            _pData   = imgRes.GetProperty("Data", instFlags);
        }

        private static void Premultiply(Color[] colors)
        {
            Span<uint> packed = MemoryMarshal.Cast<Color, uint>(colors);
            for (int i = 0; i < packed.Length; i++)
            {
                uint px = packed[i];
                uint a = px >> 24;
                if (a == 255u) continue;
                if (a == 0u) { packed[i] = 0u; continue; }
                uint r = ((px & 0xFFu) * a) / 255u;
                uint g = (((px >> 8) & 0xFFu) * a) / 255u;
                uint b = (((px >> 16) & 0xFFu) * a) / 255u;
                packed[i] = (a << 24) | (b << 16) | (g << 8) | r;
            }
        }

        private static unsafe IRawTextureData TryLoadNative(string path, bool forRawData)
        {
            if (_nativeDisabled) return null;
            IntPtr surf = IntPtr.Zero;
            IntPtr conv = IntPtr.Zero;
            try
            {
                surf = IMG_Load(path);
                if (surf == IntPtr.Zero) return null;
                conv = SDL_ConvertSurfaceFormat(surf, SDL_PIXELFORMAT_ABGR8888, 0);
                if (conv == IntPtr.Zero) return null;

                int w = Marshal.ReadInt32(conv, 16);
                int h = Marshal.ReadInt32(conv, 20);
                int pitch = Marshal.ReadInt32(conv, 24);
                IntPtr pixels = Marshal.ReadIntPtr(conv, 32);
                if (w <= 0 || h <= 0 || pixels == IntPtr.Zero) return null;

                var colors = new Color[w * h];
                int rowBytes = w * 4;
                if (pitch == rowBytes)
                {
                    new ReadOnlySpan<Color>((void*)pixels, w * h).CopyTo(colors);
                }
                else
                {
                    byte* srcBase = (byte*)pixels;
                    for (int y = 0; y < h; y++)
                        new ReadOnlySpan<Color>(srcBase + (long)y * pitch, w).CopyTo(colors.AsSpan(y * w, w));
                }
                if (!forRawData) Premultiply(colors);
                return new SimpleRawTextureData(w, h, colors);
            }
            catch (DllNotFoundException) { _nativeDisabled = true; return null; }
            catch (EntryPointNotFoundException) { _nativeDisabled = true; return null; }
            catch { return null; }
            finally
            {
                if (conv != IntPtr.Zero) SDL_FreeSurface(conv);
                if (surf != IntPtr.Zero) SDL_FreeSurface(surf);
            }
        }

        public static IRawTextureData LoadRawImageData(FileInfo file, bool forRawData)
        {
            var native = TryLoadNative(file.FullName, forRawData);
            if (native != null) return native;

            EnsureStbInit();
            byte[] fileBytes = File.ReadAllBytes(file.FullName);
            object res = _fromMemory.Invoke(null, new object[] { fileBytes, _rgbaEnum });
            int w = (int)_pWidth.GetValue(res);
            int h = (int)_pHeight.GetValue(res);
            byte[] bytes = (byte[])_pData.GetValue(res);
            var colors = new Color[w * h];
            MemoryMarshal.Cast<byte, Color>(bytes.AsSpan(0, colors.Length * 4)).CopyTo(colors);
            if (!forRawData) Premultiply(colors);
            return new SimpleRawTextureData(w, h, colors);
        }
    }
}