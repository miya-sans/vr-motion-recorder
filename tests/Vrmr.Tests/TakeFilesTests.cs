using System.IO;
using Xunit;

namespace VRMR.Tests
{
    public class TakeFilesTests
    {
        [Theory]
        [InlineData("Dance: take 1?", "Dance_ take 1_")]
        [InlineData("  Sway.  ", "Sway")]
        [InlineData(@"a/b\c", "a_b_c")]
        [InlineData("con", "con_")]
        [InlineData("   ", null)]
        public void FileNamesFollowTakeNamesOnEverySystem(string name, string file)
        {
            Assert.Equal(file, TakeFiles.FileNameFor(name));
        }

        [Fact]
        public void LongNamesAreCut()
        {
            Assert.Equal(80, TakeFiles.FileNameFor(new string('x', 200)).Length);
        }

        [Fact]
        public void TakeAndItsSoundMoveToTheNameAndATakenNameGetsANumber()
        {
            using var tmp = new TempDir();
            string take = tmp.File("2026-12-04_10-00-00.vrmr"), other = tmp.File("Dance.vrmr");
            File.WriteAllText(take, "take");
            File.WriteAllText(TakeAudio.PathFor(take), "sound");
            File.WriteAllText(other, "another take");

            string moved = TakeFiles.MoveToName(take, "Dance");
            Assert.Equal(tmp.File("Dance (2).vrmr"), moved);
            Assert.False(File.Exists(take));
            Assert.Equal("take", File.ReadAllText(moved));
            Assert.Equal("sound", File.ReadAllText(TakeAudio.PathFor(moved)));
            Assert.Equal("another take", File.ReadAllText(other));

            // its own name, numbered or not, stays where it is
            Assert.Equal(moved, TakeFiles.MoveToName(moved, "Dance"));
            Assert.Equal(moved, TakeFiles.MoveToName(moved, ""));
            Assert.Equal(tmp.File("Sway.vrmr"), TakeFiles.MoveToName(moved, "Sway"));
        }
    }
}
