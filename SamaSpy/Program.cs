// SamaSpy: runs the installed SAMA.exe unmodified in a separate AppDomain and logs every
// byte it exchanges with the displays through RJCP.IO.Ports.SerialPortStream.
//
// Output (next to SamaSpy.exe, in .\captures):
//   cap_<time>.log  human-readable summary (commands decoded, replies as text)
//   cap_<time>.bin  raw records: int64 ticks | byte dir (0=write,1=read) | byte portLen | port ascii | int32 len | data
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using HarmonyLib;

namespace SamaSpy
{
    internal static class Program
    {
        public const string DefaultSamaDir = @"C:\Program Files (x86)\SAMA\SAMA\SAMA_Multi_Eng2";

        [STAThread]
        private static int Main(string[] args)
        {
            string samaDir = args.Length > 0 ? args[0] : DefaultSamaDir;
            string exe = Path.Combine(samaDir, "SAMA.exe");
            string myDir = AppDomain.CurrentDomain.BaseDirectory;

            var setup = new AppDomainSetup
            {
                ApplicationBase = samaDir,
                ApplicationName = "SAMA",
                ConfigurationFile = exe + ".config",
            };
            var domain = AppDomain.CreateDomain("SAMA", null, setup);
            var host = (SpyHost)domain.CreateInstanceFromAndUnwrap(
                Assembly.GetExecutingAssembly().Location, typeof(SpyHost).FullName);
            return host.Run(myDir, samaDir, exe);
        }
    }

    public sealed class SpyHost : MarshalByRefObject
    {
        private static string s_myDir;

        public int Run(string myDir, string samaDir, string exe)
        {
            s_myDir = myDir;
            AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
            {
                string simple = new AssemblyName(e.Name).Name;
                // SAMA.exe's assembly name is "UsbMonitorL"; BinaryFormatter resolves theme/config
                // types by that name, which only works automatically when SAMA.exe is the process exe.
                var loaded = AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => a.GetName().Name == simple);
                if (loaded != null) return loaded;
                string p = Path.Combine(s_myDir, simple + ".dll");
                return File.Exists(p) ? Assembly.LoadFrom(p) : null;
            };
            Environment.CurrentDirectory = samaDir;
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            {
                Capture.Note("UNHANDLED: " + e.ExceptionObject);
                Capture.Close();
            };

            string capDir = Path.Combine(myDir, "captures");
            Directory.CreateDirectory(capDir);
            Capture.Open(Path.Combine(capDir, "cap_" + DateTime.Now.ToString("yyyyMMdd_HHmmss")));

            try
            {
                Hooks.Install(samaDir);
            }
            catch (Exception ex)
            {
                Capture.Note("HOOK INSTALL FAILED: " + ex);
            }

            try
            {
                return AppDomain.CurrentDomain.ExecuteAssembly(exe);
            }
            catch (Exception ex)
            {
                Capture.Note("SAMA EXITED WITH EXCEPTION: " + ex);
                throw;
            }
            finally
            {
                Capture.Close();
            }
        }
    }

    internal static class Capture
    {
        private static readonly object s_lock = new object();
        private static StreamWriter s_log;
        private static BinaryWriter s_bin;
        private static readonly DateTime s_start = DateTime.Now;

        public static void Open(string basePath)
        {
            s_log = new StreamWriter(basePath + ".log", false, new UTF8Encoding(false)) { AutoFlush = true };
            s_bin = new BinaryWriter(File.Create(basePath + ".bin"));
            Note("capture started " + DateTime.Now.ToString("o"));
        }

        public static void Close()
        {
            lock (s_lock)
            {
                s_log?.Flush(); s_log?.Dispose(); s_log = null;
                s_bin?.Flush(); s_bin?.Dispose(); s_bin = null;
            }
        }

        private static string Ts() => (DateTime.Now - s_start).TotalSeconds.ToString("0000.000");

        public static void Note(string msg)
        {
            lock (s_lock) s_log?.WriteLine($"{Ts()} -- {msg}");
        }

        public static void Data(string port, bool read, byte[] buf, int off, int len)
        {
            if (buf == null || len <= 0) return;
            lock (s_lock)
            {
                if (s_bin == null) return;
                s_bin.Write(DateTime.Now.Ticks);
                s_bin.Write((byte)(read ? 1 : 0));
                byte[] pn = Encoding.ASCII.GetBytes(port ?? "?");
                s_bin.Write((byte)pn.Length);
                s_bin.Write(pn);
                s_bin.Write(len);
                s_bin.Write(buf, off, len);
                if (len > 4096 || (len == 250 && !(buf[off + 1] == 0xEF && buf[off + 2] == 0x69)))
                    s_bin.Flush();
                s_log?.WriteLine($"{Ts()} {port,-5} {(read ? "<<" : ">>")} {Describe(buf, off, len, read)}");
            }
        }

        private static string Describe(byte[] b, int off, int len, bool read)
        {
            if (!read && len >= 10 && b[off + 1] == 0xEF && b[off + 2] == 0x69)
            {
                int cmd = b[off];
                int plen = (b[off + 3] << 24) | (b[off + 4] << 16) | (b[off + 5] << 8) | b[off + 6];
                int flag = b[off + 7];
                int show = Math.Min(Math.Min(plen, 64), Math.Max(0, len - 10));
                string payload = Hex(b, off + 10, show);
                string ascii = Printable(b, off + 10, Math.Min(plen, Math.Max(0, len - 10)));
                return $"CMD {cmd} len={plen} flag={flag} pkt={len} payload[{show}]={payload}" +
                       (ascii != null ? $" \"{ascii}\"" : "");
            }
            if (read)
            {
                string t = Printable(b, off, len);
                return $"[{len}] " + (t != null ? $"\"{t}\"" : Hex(b, off, Math.Min(len, 96)));
            }
            return $"RAW [{len}] {Hex(b, off, Math.Min(len, 32))}";
        }

        private static string Hex(byte[] b, int off, int len) =>
            len <= 0 ? "" : BitConverter.ToString(b, off, len).Replace('-', ' ');

        private static string Printable(byte[] b, int off, int len)
        {
            if (len <= 0) return null;
            string s = Encoding.UTF8.GetString(b, off, len).TrimEnd('\0');
            if (s.Length == 0) return null;
            return s.All(c => c >= 32 || c == '\r' || c == '\n' || c == '\t')
                ? s.Replace("\r", "\\r").Replace("\n", "\\n") : null;
        }
    }

    internal static class Hooks
    {
        private static PropertyInfo s_portName;

        public static void Install(string samaDir)
        {
            var asm = Assembly.LoadFrom(Path.Combine(samaDir, "RJCP.SerialPortStream.dll"));
            var t = asm.GetType("RJCP.IO.Ports.SerialPortStream", true);
            s_portName = t.GetProperty("PortName");
            var h = new Harmony("samaspy");
            var bytesIII = new[] { typeof(byte[]), typeof(int), typeof(int) };

            Patch(h, t.GetMethod("Write", bytesIII), nameof(WritePrefix), null);
            Patch(h, t.GetMethod("Read", bytesIII), null, nameof(ReadPostfix));
            Patch(h, t.GetMethod("WriteAsync", new[] { typeof(byte[]), typeof(int), typeof(int), typeof(System.Threading.CancellationToken) }), nameof(WritePrefix), null);
            Patch(h, t.GetMethod("ReadAsync", new[] { typeof(byte[]), typeof(int), typeof(int), typeof(System.Threading.CancellationToken) }), null, nameof(ReadAsyncPostfix));
            Patch(h, t.GetMethod("Write", new[] { typeof(string) }), nameof(WriteStringPrefix), null);
            Patch(h, t.GetMethod("ReadExisting", Type.EmptyTypes), null, nameof(ReadStringPostfix));
            Patch(h, t.GetMethod("ReadLine", Type.EmptyTypes), null, nameof(ReadStringPostfix));
            Patch(h, t.GetMethod("ReadByte", Type.EmptyTypes), null, nameof(ReadBytePostfix));
            Patch(h, t.GetMethod("Open", Type.EmptyTypes), null, nameof(OpenPostfix));
            Patch(h, t.GetMethod("Close", Type.EmptyTypes), nameof(ClosePrefix), null);
            // SAMA resolves its own folder via WinForms Application.StartupPath and its exe via
            // Process.MainModule (used for the autostart task). Both would point at SamaSpy.exe.
            s_samaDir = samaDir;
            s_samaExe = Path.Combine(samaDir, "SAMA.exe");
            Patch(h, typeof(System.Windows.Forms.Application).GetProperty("StartupPath").GetGetMethod(), null, nameof(StartupPathPostfix));
            Patch(h, typeof(System.Windows.Forms.Application).GetProperty("ExecutablePath").GetGetMethod(), null, nameof(ExecutablePathPostfix));
            var sama = Assembly.LoadFrom(s_samaExe);
            var exeGetter = sama.GetType("媆")?.GetMethod("场", BindingFlags.Instance | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            if (exeGetter != null && exeGetter.ReturnType == typeof(string))
                Patch(h, exeGetter, null, nameof(ExecutablePathPostfix));
            else
                Capture.Note("WARNING: autostart exe-path getter not found; do not toggle autostart");
            Capture.Note("hooks installed");
        }

        private static string s_samaDir, s_samaExe;

        public static void StartupPathPostfix(ref string __result) => __result = s_samaDir;

        public static void ExecutablePathPostfix(ref string __result) => __result = s_samaExe;

        private static void Patch(Harmony h, MethodInfo target, string prefix, string postfix)
        {
            if (target == null) { Capture.Note("missing target for " + (prefix ?? postfix)); return; }
            h.Patch(target,
                prefix != null ? new HarmonyMethod(typeof(Hooks), prefix) : null,
                postfix != null ? new HarmonyMethod(typeof(Hooks), postfix) : null);
        }

        private static string Port(object inst)
        {
            try { return s_portName?.GetValue(inst) as string; } catch { return "?"; }
        }

        public static void WritePrefix(object __instance, byte[] __0, int __1, int __2) =>
            Capture.Data(Port(__instance), false, __0, __1, __2);

        public static void ReadPostfix(object __instance, byte[] __0, int __1, int __result) =>
            Capture.Data(Port(__instance), true, __0, __1, __result);

        public static void ReadAsyncPostfix(object __instance, byte[] __0, int __1, Task<int> __result)
        {
            string port = Port(__instance);
            __result?.ContinueWith(t =>
            {
                if (t.Status == TaskStatus.RanToCompletion) Capture.Data(port, true, __0, __1, t.Result);
            });
        }

        public static void WriteStringPrefix(object __instance, string __0)
        {
            var b = Encoding.ASCII.GetBytes(__0 ?? "");
            Capture.Data(Port(__instance), false, b, 0, b.Length);
        }

        public static void ReadStringPostfix(object __instance, string __result)
        {
            if (string.IsNullOrEmpty(__result)) return;
            var b = Encoding.UTF8.GetBytes(__result);
            Capture.Data(Port(__instance), true, b, 0, b.Length);
        }

        public static void ReadBytePostfix(object __instance, int __result)
        {
            if (__result >= 0) Capture.Data(Port(__instance), true, new[] { (byte)__result }, 0, 1);
        }

        public static void OpenPostfix(object __instance)
        {
            string extra = "";
            try
            {
                var t = __instance.GetType();
                extra = string.Join(" ", new[] { "BaudRate", "DtrEnable", "RtsEnable", "Handshake", "Parity", "DataBits", "StopBits" }
                    .Select(n => n + "=" + t.GetProperty(n)?.GetValue(__instance)));
            }
            catch { }
            Capture.Note($"OPEN {Port(__instance)} {extra}");
        }

        public static void ClosePrefix(object __instance) => Capture.Note($"CLOSE {Port(__instance)}");
    }
}
