using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace VRMR
{
    /// <summary>A sound a take can record: the default output device, another output device, or one program.</summary>
    public sealed class AudioSourceInfo
    {
        /// <summary>The setting's value (<see cref="Settings.AudioSource" />).</summary>
        public string Id { get; init; } = "";

        public string Name { get; init; } = "";

        /// <summary>A program's window title, to tell it apart; empty for devices.</summary>
        public string Detail { get; init; } = "";

        public bool IsProgram => Id.StartsWith(AudioSources.ProgramPrefix, StringComparison.Ordinal);
    }

    /// <summary>
    ///     The sounds that can be recorded (Windows): output devices through loopback capture, and programs with a window
    ///     through process loopback capture, which needs Windows 10 build 20348 or later.
    /// </summary>
    public static class AudioSources
    {
        public const string DevicePrefix = "device:", ProgramPrefix = "app:";
        const int GwOwner = 4, GwlExStyle = -20, WsExToolWindow = 0x80, DwmCloaked = 14;
        const uint ProcessQueryLimitedInformation = 0x1000;

        public static bool Supported => OperatingSystem.IsWindows();
        public static bool ProgramsSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348);

        /// <summary>
        ///     The default output device, every active output device, then each program with a window, by name. Call it off
        ///     the UI thread: it uses COM from an MTA thread.
        /// </summary>
        public static List<AudioSourceInfo> List()
        {
            var list = new List<AudioSourceInfo> { new() { Id = "", Name = "Default output device" } };
            if (!Supported) return list;
            try
            {
                foreach (var d in Wasapi.OutputDevices())
                    list.Add(new AudioSourceInfo { Id = DevicePrefix + d.Id, Name = d.Name });
            }
            catch (Exception ex) { AppLog.Warn("Listing output devices: " + ex.Message); }

            if (!ProgramsSupported) return list;
            var programs = new Dictionary<string, AudioSourceInfo>(StringComparer.OrdinalIgnoreCase);
            foreach ((int pid, string program, string title) in Windows())
                programs.TryAdd(program, new AudioSourceInfo
                {
                    Id = ProgramPrefix + program,
                    Name = Describe(pid) ?? program,
                    Detail = title
                });
            list.AddRange(programs.Values.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase));
            return list;
        }

        /// <summary>
        ///     The process of a program to record: the one with a window, which also records the processes it started
        ///     (a browser's tabs); 0 when the program is not running.
        /// </summary>
        public static int FindProcess(string program)
        {
            foreach ((int pid, string name, _) in Windows())
                if (string.Equals(name, program, StringComparison.OrdinalIgnoreCase))
                    return pid;
            var found = Process.GetProcessesByName(program);
            int first = found.Length > 0 ? found[0].Id : 0;
            foreach (var p in found) p.Dispose();
            return first;
        }

        /// <summary>The program part of a <see cref="ProgramPrefix" /> source, or null.</summary>
        public static string ProgramOf(string source)
        {
            return source != null && source.StartsWith(ProgramPrefix, StringComparison.Ordinal)
                ? source[ProgramPrefix.Length..]
                : null;
        }

        /// <summary>The device part of a <see cref="DevicePrefix" /> source, or null for the default device.</summary>
        public static string DeviceOf(string source)
        {
            return source != null && source.StartsWith(DevicePrefix, StringComparison.Ordinal)
                ? source[DevicePrefix.Length..]
                : null;
        }

        /// <summary>The top-level windows a user switches between (Alt+Tab), with their program and process.</summary>
        static List<(int Pid, string Program, string Title)> Windows()
        {
            var found = new List<(int, string, string)>();
            if (!Supported) return found;
            int self = Environment.ProcessId;
            var names = new Dictionary<int, string>();
            var title = new StringBuilder(256);
            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd) || GetWindow(hwnd, GwOwner) != IntPtr.Zero) return true;
                if ((GetWindowLongPtrW(hwnd, GwlExStyle).ToInt64() & WsExToolWindow) != 0) return true;
                if (DwmGetWindowAttribute(hwnd, DwmCloaked, out int cloaked, 4) == 0 && cloaked != 0) return true;
                int length = GetWindowTextLengthW(hwnd);
                if (length == 0) return true;
                GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == 0 || pid == self) return true;
                if (!names.TryGetValue((int)pid, out string program))
                    names[(int)pid] = program = ProcessName((int)pid);
                if (program == null) return true;
                title.Clear();
                title.EnsureCapacity(length + 1);
                GetWindowTextW(hwnd, title, title.Capacity);
                found.Add(((int)pid, program, title.ToString()));
                return true;
            }, IntPtr.Zero);
            return found;
        }

        /// <summary>The program's description ("Google Chrome"), or null.</summary>
        static string Describe(int pid)
        {
            IntPtr process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (process == IntPtr.Zero) return null;
            try
            {
                var path = new StringBuilder(1024);
                int size = path.Capacity;
                if (!QueryFullProcessImageNameW(process, 0, path, ref size)) return null;
                string description = FileVersionInfo.GetVersionInfo(path.ToString()).FileDescription?.Trim();
                return string.IsNullOrEmpty(description) ? null : description;
            }
            catch { return null; }
            finally { CloseHandle(process); }
        }

        static string ProcessName(int pid)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                return p.ProcessName;
            }
            catch { return null; }
        }

        delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll")]
        static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        static extern bool IsWindowVisible(IntPtr hwnd);

        [DllImport("user32.dll")]
        static extern IntPtr GetWindow(IntPtr hwnd, int command);

        [DllImport("user32.dll")]
        static extern IntPtr GetWindowLongPtrW(IntPtr hwnd, int index);

        [DllImport("user32.dll")]
        static extern int GetWindowTextLengthW(IntPtr hwnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetWindowTextW(IntPtr hwnd, StringBuilder text, int maxCount);

        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

        [DllImport("kernel32.dll")]
        static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern bool QueryFullProcessImageNameW(IntPtr process, int flags, StringBuilder path, ref int size);

        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr handle);

        [DllImport("dwmapi.dll")]
        static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
    }
}
