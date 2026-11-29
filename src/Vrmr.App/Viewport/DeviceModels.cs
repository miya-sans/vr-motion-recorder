using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using VRMR.Render;

namespace VRMR.App.Viewport
{
    /// <summary>
    ///     The headsets', controllers', trackers' and base stations' own SteamVR render models, read from the SteamVR install
    ///     (as SteamVR itself and other recorders show them). A device records its render model's name; a "{driver}" prefix
    ///     names the driver whose resources hold it. Models load once each, in the background.
    /// </summary>
    public sealed class DeviceModels
    {
        readonly Dictionary<string, Entry> _byName = new(StringComparer.OrdinalIgnoreCase);
        readonly IReadOnlyList<string> _externalDrivers;
        readonly string _runtime;
        readonly Action<Action> _post;

        /// <param name="runtimeDir">The SteamVR runtime folder, or null when SteamVR is not installed.</param>
        /// <param name="externalDrivers">Driver folders registered outside the runtime.</param>
        /// <param name="post">Runs an action on the UI thread.</param>
        public DeviceModels(string runtimeDir, IReadOnlyList<string> externalDrivers, Action<Action> post)
        {
            _runtime = runtimeDir;
            _externalDrivers = externalDrivers ?? Array.Empty<string>();
            _post = post;
        }

        /// <summary>A model finished loading (raised on the UI thread): show the scene again.</summary>
        public event Action Loaded;

        /// <summary>
        ///     The model for a render model name when it is loaded; otherwise starts loading it (once) and returns null.
        ///     Null as well when the name is empty or SteamVR has no such model.
        /// </summary>
        public MeshModel For(string renderModel)
        {
            if (string.IsNullOrEmpty(renderModel) || _runtime == null) return null;
            if (_byName.TryGetValue(renderModel, out var entry)) return entry.Model;
            entry = new Entry();
            _byName[renderModel] = entry;
            Task.Run(() =>
            {
                MeshModel model = null;
                try
                {
                    string file = ModelFile(renderModel, _runtime, _externalDrivers);
                    if (file != null) model = MeshModel.Create(LoadObj(file, renderModel));
                }
                catch (Exception ex) { AppLog.Warn("Device model " + renderModel + ": " + ex.Message); }

                if (model == null) return;
                _post(() =>
                {
                    entry.Model = model;
                    Loaded?.Invoke();
                });
            });
            return null;
        }

        /// <summary>
        ///     The OBJ file of a render model: "{driver}name" in that driver's resources, a plain name in SteamVR's own
        ///     resources, then in any driver. Null when none has it.
        /// </summary>
        public static string ModelFile(string renderModel, string runtimeDir, IReadOnlyList<string> externalDrivers)
        {
            string name = renderModel, driver = null;
            if (name.StartsWith('{'))
            {
                int close = name.IndexOf('}');
                if (close < 0) return null;
                driver = name[1..close];
                name = name[(close + 1)..];
            }

            if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
            var roots = new List<string>();
            string drivers = Path.Combine(runtimeDir, "drivers");
            if (driver != null) roots.Add(Path.Combine(drivers, driver));
            roots.AddRange(externalDrivers);
            roots.Add(runtimeDir);
            if (Directory.Exists(drivers)) roots.AddRange(Directory.GetDirectories(drivers));
            foreach (string root in roots)
            {
                string dir = Path.Combine(root, "resources", "rendermodels", name);
                if (!Directory.Exists(dir)) continue;
                string file = Path.Combine(dir, name + ".obj");
                if (File.Exists(file)) return file;
                file = Directory.GetFiles(dir, "*.obj")
                    .Where(f => !f.Contains("_low_res", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
                if (file != null) return file;
            }

            return null;
        }

        /// <summary>
        ///     Reads a render model's OBJ file (and the diffuse texture its material names) into the device's frame in Unity
        ///     axes: SteamVR's right-handed coordinates mirrored in Z, as device poses are.
        /// </summary>
        public static RigidMesh LoadObj(string file, string name)
        {
            var v = new List<Vec3>();
            var vt = new List<Vector2>();
            var vn = new List<Vec3>();
            var positions = new List<Vec3>();
            var normals = new List<Vec3>();
            var uvs = new List<Vector2>();
            var triangles = new List<int>();
            var vertexOf = new Dictionary<(int, int, int), int>();
            string material = null;
            var corners = new List<int>();
            foreach (string raw in File.ReadLines(file))
            {
                string line = raw.Trim();
                if (line.Length < 2 || line[0] == '#') continue;
                string[] t = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                switch (t[0])
                {
                    case "v" when t.Length >= 4:
                        v.Add(new Vec3(F(t[1]), F(t[2]), -F(t[3])));
                        break;
                    case "vt" when t.Length >= 3:
                        vt.Add(new Vector2(F(t[1]), F(t[2])));
                        break;
                    case "vn" when t.Length >= 4:
                        vn.Add(new Vec3(F(t[1]), F(t[2]), -F(t[3])));
                        break;
                    case "mtllib" when t.Length >= 2 && material == null:
                        material = Path.Combine(Path.GetDirectoryName(file) ?? "", line[7..].Trim());
                        break;
                    case "f" when t.Length >= 4:
                        corners.Clear();
                        for (int i = 1; i < t.Length; i++) corners.Add(Corner(t[i]));
                        // a fan; the mirror in Z turns the winding, so each triangle is reversed back
                        for (int i = 2; i < corners.Count; i++)
                        {
                            triangles.Add(corners[0]);
                            triangles.Add(corners[i]);
                            triangles.Add(corners[i - 1]);
                        }

                        break;
                }
            }

            return new RigidMesh
            {
                Name = name,
                Positions = positions.ToArray(),
                Normals = normals.ToArray(),
                Uvs = uvs.ToArray(),
                Triangles = triangles.ToArray(),
                Texture = Texture(material)
            };

            int Corner(string token)
            {
                string[] p = token.Split('/');
                int pi = Index(p[0], v.Count), ti = p.Length > 1 ? Index(p[1], vt.Count) : -1;
                int ni = p.Length > 2 ? Index(p[2], vn.Count) : -1;
                if (vertexOf.TryGetValue((pi, ti, ni), out int at)) return at;
                at = positions.Count;
                vertexOf[(pi, ti, ni)] = at;
                positions.Add(pi >= 0 ? v[pi] : Vec3.Zero);
                uvs.Add(ti >= 0 ? vt[ti] : default);
                normals.Add(ni >= 0 ? vn[ni] : Vec3.Zero);
                return at;
            }
        }

        static float F(string s)
        {
            return float.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        /// <summary>A 1-based (or negative, from the end) OBJ index as 0-based; -1 when absent or out of range.</summary>
        static int Index(string s, int count)
        {
            if (s.Length == 0 || !int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i))
                return -1;
            i = i < 0 ? count + i : i - 1;
            return i >= 0 && i < count ? i : -1;
        }

        /// <summary>The diffuse texture the material file names (PNG and other formats Skia reads), or null.</summary>
        static TexturePixels Texture(string materialFile)
        {
            if (materialFile == null || !File.Exists(materialFile)) return null;
            foreach (string raw in File.ReadLines(materialFile))
            {
                string line = raw.Trim();
                if (!line.StartsWith("map_Kd", StringComparison.Ordinal)) continue;
                string image = Path.Combine(Path.GetDirectoryName(materialFile) ?? "", line[6..].Trim());
                try { return File.Exists(image) ? Lift(SkiaTextureDecoder.Decode(image, 1024)) : null; }
                catch (InvalidDataException) { return null; }
            }

            return null;
        }

        /// <summary>
        ///     Raises the darkest tones (most devices are black plastic) so a model stands out against the dark view; white
        ///     stays white.
        /// </summary>
        static TexturePixels Lift(TexturePixels pixels)
        {
            const int floor = 80;
            int[] px = pixels.Argb;
            for (int i = 0; i < px.Length; i++)
            {
                uint c = (uint)px[i];
                uint r = (c >> 16) & 255, g = (c >> 8) & 255, b = c & 255;
                r = (uint)(floor + r * (255 - floor) / 255);
                g = (uint)(floor + g * (255 - floor) / 255);
                b = (uint)(floor + b * (255 - floor) / 255);
                px[i] = (int)((c & 0xFF000000u) | (r << 16) | (g << 8) | b);
            }

            return pixels;
        }

        sealed class Entry
        {
            public MeshModel Model;
        }
    }
}
