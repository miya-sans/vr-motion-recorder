using System;
using System.IO;
using System.Text;

namespace VRMR
{
    /// <summary>Take files named after their takes: a take's file and its sound move when the take is renamed.</summary>
    public static class TakeFiles
    {
        const int MaxLength = 80;
        const string Invalid = "<>:\"/\\|?*";

        static readonly string[] Reserved =
        {
            "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        /// <summary>
        ///     The file name (without extension) for a take's name, the same on every system: characters a Windows file
        ///     name cannot hold become "_", and it is cut to 80 characters. Null when nothing is left.
        /// </summary>
        public static string FileNameFor(string name)
        {
            var sb = new StringBuilder();
            foreach (char c in (name ?? "").Trim()) sb.Append(Invalid.IndexOf(c) >= 0 || char.IsControl(c) ? '_' : c);
            string s = sb.ToString().TrimEnd('.', ' ');
            if (s.Length > MaxLength) s = s[..MaxLength].TrimEnd('.', ' ');
            if (s.Length == 0) return null;
            return Array.IndexOf(Reserved, s.ToUpperInvariant()) >= 0 ? s + "_" : s;
        }

        /// <summary>
        ///     Moves a take file and its sound file (<see cref="TakeAudio" />) to the take's name in the same folder, as
        ///     "Name (2)" and so on when that is taken. Returns the take's new path, or <paramref name="path" /> when its
        ///     name already fits or gives no file name.
        /// </summary>
        public static string MoveToName(string path, string name)
        {
            string baseName = FileNameFor(name);
            if (path == null || baseName == null) return path;
            string dir = Path.GetDirectoryName(path) ?? "";
            string target = null;
            for (int n = 1; target == null; n++)
            {
                string candidate = Path.Combine(dir, (n == 1 ? baseName : $"{baseName} ({n})") + ".vrmr");
                if (string.Equals(candidate, path, StringComparison.OrdinalIgnoreCase)) return path;
                if (!File.Exists(candidate) && !File.Exists(TakeAudio.PathFor(candidate))) target = candidate;
            }

            File.Move(path, target);
            string sound = TakeAudio.PathFor(path);
            try
            {
                if (File.Exists(sound)) File.Move(sound, TakeAudio.PathFor(target));
            }
            catch (Exception ex) { AppLog.Warn("Moving the take's sound file: " + ex.Message); }

            return target;
        }
    }
}
