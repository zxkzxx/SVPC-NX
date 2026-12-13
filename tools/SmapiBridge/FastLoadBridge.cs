using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace SvpcSmapiBridge
{
    public static class FastLoadBridge
    {
        private static readonly HashSet<string> _modDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static bool _hooked;

        private static void EnsureHook()
        {
            if (_hooked) return;
            _hooked = true;
            AppDomain.CurrentDomain.AssemblyResolve += (sender, args) =>
            {
                try
                {
                    string name = new AssemblyName(args.Name).Name;
                    if (string.IsNullOrEmpty(name)) return null;
                    lock (_modDirs)
                    {
                        foreach (string dir in _modDirs)
                        {
                            string cand = Path.Combine(dir, name + ".dll");
                            if (File.Exists(cand))
                                return Assembly.UnsafeLoadFrom(cand);
                        }
                    }
                }
                catch { }
                return null;
            };
        }

        public static Assembly LoadDirect(FileInfo assemblyFile)
        {
            if (assemblyFile == null || !assemblyFile.Exists) return null;
            EnsureHook();
            string dir = assemblyFile.DirectoryName;
            if (!string.IsNullOrEmpty(dir))
            {
                lock (_modDirs) _modDirs.Add(dir);
            }
            return Assembly.UnsafeLoadFrom(assemblyFile.FullName);
        }
    }
}