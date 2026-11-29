using System;
using System.Numerics;

namespace VRMR.Render
{
    /// <summary>
    ///     A rigid mesh in a device's own frame (metres, Unity axes), such as a SteamVR render model: plain data the host
    ///     loads, which <see cref="MeshModel.Create(RigidMesh)" /> packs for the GPU.
    /// </summary>
    public sealed class RigidMesh
    {
        /// <summary>The model's name (SteamVR's render model name).</summary>
        public string Name = "";

        /// <summary>Normals per vertex; zero where unknown.</summary>
        public Vec3[] Normals = Array.Empty<Vec3>();

        public Vec3[] Positions = Array.Empty<Vec3>();

        /// <summary>The texture, or null for the plain mesh colour.</summary>
        public TexturePixels Texture;

        /// <summary>Three vertex indices per triangle.</summary>
        public int[] Triangles = Array.Empty<int>();

        /// <summary>Texture coordinates per vertex, v running up as in OBJ files.</summary>
        public Vector2[] Uvs = Array.Empty<Vector2>();
    }
}
