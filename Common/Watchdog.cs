using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Threading;

namespace DesktopStacks
{
    /// Watches the UI thread from its own thread. When the UI is stuck (desktop clicks go unanswered) for 5 s,
    /// writes hang.log and, once per run, hang.dmp (createdump, the .NET dump tool next to the exe) so the stuck
    /// call can be found afterwards. Also writes health.log every hour (memory, threads, handles) to spot leaks.
    static class Watchdog
    {
        const int StuckMs = 5000;
        static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DesktopStacks");
        static long _pending; // tick count when the unanswered ping was sent, 0 = answered

        public static void Start(Dispatcher ui) => new Thread(() => Run(ui)) { IsBackground = true, Name = "Watchdog" }.Start();

        static void Run(Dispatcher ui)
        {
            // A dump is a copy of the app's memory (file names, clipboard): keep it a week, then delete it.
            try { var old = Path.Combine(Dir, "hang.dmp"); if (File.Exists(old) && (DateTime.Now - File.GetLastWriteTime(old)).TotalDays > 7) File.Delete(old); } catch (Exception) { }
            long stuckSince = 0, last = Environment.TickCount64;
            bool dumped = false;
            var nextHealth = DateTime.Now;
            while (true)
            {
                Thread.Sleep(1000);
                long now = Environment.TickCount64;
                // Woke from sleep / hibernate (the clock jumped): the pending ping says nothing about the UI.
                if (now - last > 3000) Interlocked.Exchange(ref _pending, 0);
                last = now;
                // One ping at a time, at Normal priority: the same queue a desktop click waits in.
                if (Interlocked.CompareExchange(ref _pending, now, 0) == 0)
                    ui.InvokeAsync(() => Interlocked.Exchange(ref _pending, 0), DispatcherPriority.Normal);
                long sent = Interlocked.Read(ref _pending), silent = sent == 0 ? 0 : now - sent;
                if (silent > StuckMs && stuckSince == 0)
                {
                    stuckSince = now - silent;
                    Log("hang.log", $"UI stuck for {silent / 1000} s");
                    if (!dumped) { dumped = true; Dump(); }
                }
                else if (silent <= 2000 && stuckSince != 0)
                {
                    Log("hang.log", $"UI back after {(now - stuckSince) / 1000} s");
                    stuckSince = 0;
                }
                if (DateTime.Now >= nextHealth) { nextHealth = DateTime.Now.AddHours(1); Health(); }
            }
        }

        [DllImport("dbghelp.dll", SetLastError = true)]
        static extern bool MiniDumpWriteDump(IntPtr process, int pid, Microsoft.Win32.SafeHandles.SafeFileHandle file, int type, IntPtr exc, IntPtr user, IntPtr callback);

        static void Dump()
        {
            try
            {
                string file = Path.Combine(Dir, "hang.dmp"); // one file, overwritten
                // The flags of a .NET "heap" dump: enough for dotnet-dump to show every thread's managed stack.
                const int type = 0x1 /*DataSegs*/ | 0x4 /*HandleData*/ | 0x20 /*UnloadedModules*/ | 0x200 /*PrivateReadWriteMemory*/
                               | 0x800 /*FullMemoryInfo*/ | 0x1000 /*ThreadInfo*/ | 0x20000 /*IgnoreInaccessibleMemory*/;
                using var p = Process.GetCurrentProcess();
                using var fs = new FileStream(file, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
                bool ok = MiniDumpWriteDump(p.Handle, p.Id, fs.SafeFileHandle, type, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                Log("hang.log", ok ? $"dump written: {file} ({fs.Length >> 20} MB)" : $"dump failed: error {Marshal.GetLastWin32Error()}");
            }
            catch (Exception e) { Log("hang.log", "dump failed: " + e.Message); }
        }

        [DllImport("user32.dll")] static extern uint GetGuiResources(IntPtr process, uint flags);

        static void Health()
        {
            using var p = Process.GetCurrentProcess();
            Log("health.log", $"private {p.PrivateMemorySize64 >> 20} MB, managed {GC.GetTotalMemory(false) >> 20} MB, " +
                              $"threads {p.Threads.Count}, handles {p.HandleCount}, GDI {GetGuiResources(p.Handle, 0)}, USER {GetGuiResources(p.Handle, 1)}");
        }

        static void Log(string name, string text)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                File.AppendAllText(Path.Combine(Dir, name), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {text}\n");
            }
            catch (Exception) { }
        }
    }
}
