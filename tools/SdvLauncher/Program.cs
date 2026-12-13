using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using System.Threading.Tasks;

namespace SvpcNxLauncher
{
    internal sealed class QuietTraceListener : TraceListener
    {
        public override void Write(string message) { }
        public override void WriteLine(string message) { }
        public override void Fail(string message) { }
        public override void Fail(string message, string detailMessage) { }
    }

    internal static class Program
    {
        private const string BaseDir = "/switch/SVPC-NX";
        private const string LogPath = "/switch/SVPC-NX/boot.log";
        private const string SmapiLogPath = "/switch/SVPC-NX/smapi_console.log";

        internal static void Log(string msg)
        {
            try { File.AppendAllText(LogPath, $"[{DateTime.UtcNow:HH:mm:ss.fff}] {msg}\n"); } catch { }
        }

        private static bool InstallNoOpDebugProvider()
        {
            try
            {
                Type dpType = typeof(object).Assembly.GetType("System.Diagnostics.DebugProvider")
                           ?? typeof(Debug).Assembly.GetType("System.Diagnostics.DebugProvider");
                if (dpType == null) return false;
                var ab = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("SvpcNoOpDebug"), AssemblyBuilderAccess.Run);
                var mb = ab.DefineDynamicModule("Main");
                var tb = mb.DefineType("NoOpDebugProvider", TypeAttributes.Public | TypeAttributes.Sealed, dpType);
                foreach (var m in dpType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (!m.IsVirtual || m.IsFinal) continue;
                    if (m.Name != "Fail" && m.Name != "Write" && m.Name != "WriteLine" && m.Name != "WriteCore") continue;
                    var pTypes = Array.ConvertAll(m.GetParameters(), p => p.ParameterType);
                    var om = tb.DefineMethod(m.Name, MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig, m.ReturnType, pTypes);
                    var il = om.GetILGenerator();
                    il.Emit(OpCodes.Ret);
                    tb.DefineMethodOverride(om, m);
                }
                object instance = Activator.CreateInstance(tb.CreateType());
                MethodInfo setProvider = typeof(Debug).GetMethod("SetProvider", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (setProvider != null) { setProvider.Invoke(null, new[] { instance }); return true; }
                FieldInfo sProv = typeof(Debug).GetField("s_provider", BindingFlags.NonPublic | BindingFlags.Static);
                if (sProv != null) { sProv.SetValue(null, instance); return true; }
            }
            catch { }
            return false;
        }

        public static void Main(string[] args)
        {
            try { File.WriteAllText(LogPath, "=== SVPC-NX 0.1.0 Boot Log ===\n"); } catch { }
            bool noOpOk = InstallNoOpDebugProvider();
            try { Trace.Listeners.Clear(); Trace.Listeners.Add(new QuietTraceListener()); } catch { }
            Log($"Launcher started. NoOpDebugProvider={noOpOk}");

            AppDomain.CurrentDomain.UnhandledException += (s, e) => Log("UNHANDLED: " + e.ExceptionObject);
            TaskScheduler.UnobservedTaskException += (s, e) => { Log("UNOBSERVED: " + e.Exception); e.SetObserved(); };

            AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
            {
                try
                {
                    string dllName = new AssemblyName(e.Name).Name + ".dll";
                    string p1 = Path.Combine(BaseDir, dllName);
                    if (File.Exists(p1)) return Assembly.LoadFrom(p1);
                    string p2 = Path.Combine(BaseDir, "smapi-internal", dllName);
                    if (File.Exists(p2)) return Assembly.LoadFrom(p2);
                }
                catch { }
                return null;
            };

            try
            {
                string saveRoot = Path.Combine(BaseDir, "saves");
                Environment.SetEnvironmentVariable("HOME", saveRoot);
                Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", saveRoot);
                Environment.SetEnvironmentVariable("XDG_DATA_HOME", saveRoot);

                Directory.CreateDirectory(Path.Combine(saveRoot, "StardewValley", "Saves"));
                Directory.CreateDirectory(Path.Combine(saveRoot, "StardewValley", "ErrorLogs"));
                Directory.CreateDirectory(Path.Combine(BaseDir, "Mods"));
                Directory.SetCurrentDirectory(BaseDir);

                string smapiPath = Path.Combine(BaseDir, "StardewModdingAPI.dll");
                if (File.Exists(smapiPath))
                {
                    try
                    {
                        var swLog = new StreamWriter(SmapiLogPath, false) { AutoFlush = false };
                        Console.SetOut(swLog);
                        Console.SetError(swLog);
                        Console.SetIn(new StringReader(""));
                    }
                    catch { }

                    Log("Launching SMAPI 4.5.2 (StardewModdingAPI.dll)...");
                    Assembly smapiAsm = Assembly.LoadFrom(smapiPath);
                    Type progType = smapiAsm.GetType("StardewModdingAPI.Program", throwOnError: true);
                    MethodInfo mainMethod = progType.GetMethod("Main", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    string[] smapiArgs = new[] { "--mods-path", Path.Combine(BaseDir, "Mods") };
                    mainMethod.Invoke(null, new object[] { smapiArgs });
                    Log("SMAPI Main returned cleanly.");
                }
                else
                {
                    Log("SMAPI not found, launching vanilla Stardew Valley.dll...");
                    Assembly asm = Assembly.LoadFrom(Path.Combine(BaseDir, "Stardew Valley.dll"));
                    Type progType = asm.GetType("StardewValley.Program", throwOnError: true);
                    MethodInfo mainMethod = progType.GetMethod("Main", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    mainMethod.Invoke(null, new object[] { args ?? Array.Empty<string>() });
                    Log("Vanilla Main returned cleanly.");
                }
            }
            catch (Exception ex)
            {
                Log("FATAL:\n" + ex);
            }
        }
    }
}
