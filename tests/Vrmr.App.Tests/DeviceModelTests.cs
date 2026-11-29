using System;
using System.IO;
using VRMR.App.Viewport;
using Xunit;

namespace VRMR.App.Tests
{
    /// <summary>Finding and reading SteamVR render models for the devices in the 3D view.</summary>
    public class DeviceModelTests
    {
        static string Model(string root, string name, string text)
        {
            string dir = Path.Combine(root, "resources", "rendermodels", name);
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, name + ".obj");
            File.WriteAllText(file, text);
            return file;
        }

        [Fact]
        public void ADriverPrefixPicksThatDriversModelAndPlainNamesSteamVrsOwn()
        {
            using var data = new ScratchData();
            string runtime = Path.Combine(data.Root, "SteamVR"), external = Path.Combine(data.Root, "external");
            string own = Model(runtime, "generic_tracker", "v 0 0 0");
            string htc = Model(Path.Combine(runtime, "drivers", "htc"), "vr_tracker_vive_3_0", "v 0 0 0");
            string other = Model(external, "tundra_tracker", "v 0 0 0");
            string[] drivers = { external };

            Assert.Equal(htc, DeviceModels.ModelFile("{htc}vr_tracker_vive_3_0", runtime, drivers));
            Assert.Equal(own, DeviceModels.ModelFile("generic_tracker", runtime, drivers));
            // a driver's model asked for without its prefix, and one from a driver outside the runtime
            Assert.Equal(htc, DeviceModels.ModelFile("vr_tracker_vive_3_0", runtime, drivers));
            Assert.Equal(other, DeviceModels.ModelFile("{tundra_labs}tundra_tracker", runtime, drivers));
            Assert.Null(DeviceModels.ModelFile("missing", runtime, drivers));
            Assert.Null(DeviceModels.ModelFile("{broken", runtime, drivers));
            Assert.Null(DeviceModels.ModelFile("../escape", runtime, drivers));
        }

        [Fact]
        public void AnObjModelIsMirroredIntoUnityAxesWithItsFacesAsTriangles()
        {
            using var data = new ScratchData();
            string file = Model(data.Root, "quad", string.Join("\n",
                "# a unit quad in front of the device, facing it, as SteamVR models are (-Z forward)",
                "mtllib quad.mtl",
                "v -1 0 -2", "v 1 0 -2", "v 1 1 -2", "v -1 1 -2",
                "vt 0 0", "vt 1 0", "vt 1 1", "vt 0 1",
                "vn 0 0 1",
                "f 1/1/1 2/2/1 3/3/1 -1/4/-1"));
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(file)!, "quad.mtl"), "newmtl m\nmap_Kd missing.png\n");

            var mesh = DeviceModels.LoadObj(file, "quad");
            Assert.Equal("quad", mesh.Name);
            Assert.Equal(4, mesh.Positions.Length);
            Assert.Equal(6, mesh.Triangles.Length);
            // SteamVR's -Z (forward) is Unity's +Z
            Assert.All(mesh.Positions, p => Assert.Equal(2, p.z));
            Assert.All(mesh.Normals, n => Assert.Equal(-1, n.z));
            Assert.Equal(1, mesh.Uvs[2].Y);
            Assert.Null(mesh.Texture);
            Assert.Equal(2, VRMR.Render.MeshModel.Create(mesh).TriangleCount);
        }

        [Fact]
        public void WithoutSteamVrNoModelIsLoaded()
        {
            var models = new DeviceModels(null, Array.Empty<string>(), a => a());
            Assert.Null(models.For("{htc}vr_tracker_vive_3_0"));
            Assert.Null(models.For(""));
        }
    }
}
