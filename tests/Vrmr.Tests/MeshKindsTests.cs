using Xunit;

namespace VRMR.Tests
{
    /// <summary>What an avatar's mesh is, from its name and materials, for the view's Clothes, Underwear and Kemono toggles.</summary>
    public class MeshKindsTests
    {
        [Theory]
        [InlineData("Body", MeshKind.Body)]
        [InlineData("Body all", MeshKind.Body)]
        [InlineData("Hair_back", MeshKind.Hair)]
        [InlineData("Hair_half twin tail", MeshKind.Hair)]
        [InlineData("Hair_accessories_band", MeshKind.Accessory)]
        [InlineData("Cloth_dress", MeshKind.Clothes)]
        [InlineData("Costume_Sneakers", MeshKind.Clothes)]
        [InlineData("outfit_cloth/beret", MeshKind.Clothes)]
        [InlineData("Cloth_underwear_brassiere", MeshKind.Underwear)]
        [InlineData("Bra", MeshKind.Underwear)]
        [InlineData("Pants", MeshKind.Underwear)]
        [InlineData("Fox_tail", MeshKind.Kemono)]
        [InlineData("Kemono_Ear", MeshKind.Kemono)]
        [InlineData("Back_wings", MeshKind.Kemono)]
        [InlineData("Advanced/AFK/position/cat_tail", MeshKind.Kemono)]
        [InlineData("Bracelet", MeshKind.Accessory)]
        [InlineData("Heart", MeshKind.Clothes)]
        public void ANameSaysWhatAMeshIs(string name, MeshKind kind)
        {
            Assert.Equal(kind, MeshKinds.Of(name));
        }

        [Fact]
        public void MaterialsDecideWhenTheNameSaysNothing()
        {
            Assert.Equal(MeshKind.Hair, MeshKinds.Of("Mesh_012", new[] { "lilToon_Hair" }));
            Assert.Equal(MeshKind.Body, MeshKinds.Of("Mesh_013", new[] { "Skin" }));
            Assert.Equal(MeshKind.Clothes, MeshKinds.Of("Mesh_014"));
        }
    }
}
