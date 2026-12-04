using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VRMR.App.Composition;
using VRMR.App.Platform;
using VRMR.App.Services;
using VRMR.App.ViewModels;
using VRMR.App.Views;
using Xunit;

namespace VRMR.App.Tests
{
    /// <summary>A long take split into its dances: the parts, opening and saving one, the library rows and undo.</summary>
    [Collection("app")]
    public class TakePartsTests
    {
        static (ScratchData data, ManualDispatcher ui, AppHost host) Start()
        {
            var data = new ScratchData();
            var ui = new ManualDispatcher();
            return (data, ui, data.NewHost(ui));
        }

        /// <summary>Still 5 s, dancing 25 s, still 5 s, dancing 25 s, still 5 s: a headset and two controllers.</summary>
        static string SaveSession(string dir)
        {
            var rec = new Recording { Name = "Session", AvatarName = "Test avatar", Profile = AvatarProfile.Generic() };
            var devices = new[]
            {
                rec.AddStream(StreamKind.OpenVRDevice, "hmd", Info("P-HMD", 1, 0)),
                rec.AddStream(StreamKind.OpenVRDevice, "left", Info("P-L", 2, 1)),
                rec.AddStream(StreamKind.OpenVRDevice, "right", Info("P-R", 2, 2))
            };
            var home = new[] { new Vec3(0, 1.6f, 0), new Vec3(-0.3f, 1f, 0.25f), new Vec3(0.3f, 1f, 0.25f) };
            for (int i = 0; i <= 65 * 30; i++)
            {
                double t = i / 30.0;
                bool dancing = t is >= 5 and < 30 or >= 35 and < 60;
                for (int d = 0; d < devices.Length; d++)
                {
                    float a = dancing ? 0.25f : 0.005f;
                    var offset = new Vec3((float)Math.Sin(t * 9 + d) * a, (float)Math.Cos(t * 9 + d) * a * 0.4f, 0);
                    devices[d].Add(t, home[d] + offset, Quat.Identity);
                }
            }

            rec.RecomputeDuration();
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "session.vrmr");
            RecordingIO.Save(rec, path);
            return path;
        }

        static Dictionary<string, object> Info(string serial, int deviceClass, int role)
        {
            return new Dictionary<string, object> { ["serial"] = serial, ["class"] = deviceClass, ["role"] = role };
        }

        static async Task SplitAsync(ManualDispatcher ui, AppHost host)
        {
            var split = host.Parts.SplitAtPausesAsync(new MotionPauses.Options { MinPart = 10 });
            Assert.True(ui.WaitFor(() => split.IsCompleted, 20000), "the split did not finish");
            Assert.Equal(2, await split);
        }

        [Fact]
        public async Task SplittingAddsPartsThatUndoTakesBackWithoutSolvingAgain()
        {
            var (data, ui, host) = Start();
            using (data)
            using (host)
            {
                var s = host.Session;
                string path = SaveSession(data.TakesDir);
                Assert.True(await s.OpenAsync(path));
                Assert.True(await s.WhenSolvedWith(ui));
                await SplitAsync(ui, host);

                Assert.Equal(new[] { "Session Part 1", "Session Part 2" }, s.Take.Parts.Select(p => p.Name).ToArray());
                Assert.InRange(s.Take.Parts[0].Start, 3, 5);
                Assert.InRange(s.Take.Parts[1].End(s.Take.Duration), 60, 62);
                Assert.Equal(0, s.Take.Edits.TrimIn); // the whole take is as it was
                Assert.True(s.Dirty);
                Assert.Equal(SolveState.Done, s.Solve);

                s.Undo();
                Assert.Empty(s.Take.Parts);
                Assert.Equal(SolveState.Done, s.Solve);
                s.Redo();
                Assert.Equal(2, s.Take.Parts.Count);
            }
        }

        [Fact]
        public async Task APartOpensSavesIntoItsTakeAndListsUnderIt()
        {
            var (data, ui, host) = Start();
            using (data)
            using (host)
            {
                var s = host.Session;
                string path = SaveSession(data.TakesDir);
                var library = new LibraryViewModel(host);
                Assert.True(ui.WaitFor(() => library.Items.Count == 1), "the take was not listed");
                Assert.True(await s.OpenAsync(path));
                await SplitAsync(ui, host);
                // the unsaved parts already show under the take
                Assert.True(ui.WaitFor(() => library.Items.Count == 3), "the parts were not listed");
                Assert.True(library.Items[1].IsPart);
                Assert.Equal("2 parts", library.Items[0].PartsLabel);

                string id = s.Take.Parts[1].Id;
                double start = s.Take.Parts[1].Start;
                Assert.True(await s.OpenAsync(path, false, id)); // saves the split first
                Assert.Equal(id, s.Take.PartId);
                Assert.Equal("Session Part 2", s.Take.Name);
                Assert.Equal(start, s.Take.Edits.TrimIn, 6);
                Assert.True(s.IsOpen(path, id));
                Assert.False(s.IsOpen(path));

                s.SetName("Second dance");
                s.Edit("trimIn", e => e.TrimIn = start + 2);
                Assert.True(await s.SaveAsync());
                var file = RecordingIO.Load(path);
                Assert.Equal("Session", file.Name);
                Assert.Equal(0, file.Edits.TrimIn);
                Assert.Equal("Second dance", file.Parts[1].Name);
                Assert.Equal(start + 2, file.Parts[1].Edits.TrimIn, 6);
                Assert.Equal(2, RecordingIO.ReadSummary(path).Parts.Count);

                Assert.True(ui.WaitFor(() => library.Selected?.PartId == id), "the open part was not selected");
                Assert.StartsWith("Second dance", library.Selected.Name);

                library.TogglePartsCommand.Execute(library.Items[0]);
                Assert.Single(library.Items);
                library.TogglePartsCommand.Execute(library.Items[0]);
                Assert.Equal(3, library.Items.Count);
            }
        }

        [Fact]
        public async Task DoubleClickedPartOpensAndStartAndEndThenTrimOnlyIt()
        {
            var (data, ui, host) = Start();
            using (data)
            using (host)
            {
                var s = host.Session;
                string path = SaveSession(data.TakesDir);
                Assert.True(await s.OpenAsync(path));
                Assert.True(host.Parts.SplitAt(30));
                var timeline = new TimelineViewModel(s, host.Clock, ui, host.Parts);
                string first = s.Take.Parts[0].Id, second = s.Take.Parts[1].Id;
                timeline.EditPart(second);
                Assert.True(await ui.WaitForAsync(() => s.Take?.PartId == second), "the part did not open");

                host.Clock.Seek(35, s.Take.Duration);
                timeline.SetIn();
                Assert.Equal(35, s.Take.Edits.TrimIn, 6);
                host.Clock.Seek(20, s.Take.Duration);
                timeline.SetIn(); // never into the part before it
                Assert.Equal(30, s.Take.Edits.TrimIn, 6);
                host.Clock.Seek(50, s.Take.Duration);
                timeline.SetOut();
                Assert.Equal(50, s.Take.Edits.TrimOut, 6);
                var before = s.Take.Parts.Single(p => p.Id == first);
                Assert.Equal(0, before.Start, 6);
                Assert.Equal(30, before.End(s.Take.Duration), 6);

                timeline.EditPart(first);
                Assert.True(await ui.WaitForAsync(() => s.Take?.PartId == first), "the other part did not open");
                Assert.Equal(50, s.Take.Parts.Single(p => p.Id == second).End(s.Take.Duration), 6);
            }
        }

        [Fact]
        public async Task SwitchingBetweenPartsKeepsTheRecordingAndItsSolves()
        {
            var (data, ui, host) = Start();
            using (data)
            using (host)
            {
                var s = host.Session;
                string path = SaveSession(data.TakesDir);
                Assert.True(await s.OpenAsync(path));
                Assert.True(await s.WhenSolvedWith(ui));
                var streams = s.Take.Streams;
                var wholeClip = s.Clip;
                Assert.True(host.Parts.SplitAt(30));
                string id = s.Take.Parts[1].Id;

                Assert.True(await s.OpenAsync(path, false, id)); // saves the split, reads nothing from disk
                Assert.Same(streams, s.Take.Streams);
                Assert.True(await s.WhenSolvedWith(ui));
                var partClip = s.Clip;

                Assert.True(await s.OpenAsync(path));
                Assert.Same(streams, s.Take.Streams);
                Assert.Equal(SolveState.Done, s.Solve);
                Assert.Same(wholeClip, s.Clip);
                Assert.Equal(2, s.Take.Parts.Count);

                Assert.True(await s.OpenAsync(path, false, id));
                Assert.Equal(SolveState.Done, s.Solve);
                Assert.Same(partClip, s.Clip);
            }
        }

        [Fact]
        public async Task SplittingAtThePlayheadCutsThePartUnderIt()
        {
            var (data, ui, host) = Start();
            using (data)
            using (host)
            {
                var s = host.Session;
                string path = SaveSession(data.TakesDir);
                Assert.True(await s.OpenAsync(path));
                Assert.False(host.Parts.SplitAt(0.5)); // too close to the start
                Assert.True(host.Parts.SplitAt(20));
                Assert.Equal(2, s.Take.Parts.Count);
                Assert.Equal(20, s.Take.Parts[0].End(s.Take.Duration), 6);
                Assert.Equal(20, s.Take.Parts[1].Start, 6);

                Assert.True(host.Parts.SplitAt(40));
                Assert.Equal(3, s.Take.Parts.Count);
                Assert.Equal(new[] { 0, 20, 40 }, s.Take.Parts.Select(p => (int)Math.Round(p.Start)).ToArray());

                Assert.True(await s.SaveAsync());
                string id = s.Take.Parts[0].Id;
                Assert.True(await s.OpenAsync(path, false, id));
                Assert.True(host.Parts.SplitAt(10));
                Assert.Equal(10, s.Take.Edits.TrimOut, 6);
                Assert.Equal(4, s.Take.Parts.Count);
                Assert.Equal(10, s.Take.Parts[1].Start, 6);
                s.Undo(); // the trim and the new part are one step
                Assert.Equal(20, s.Take.Edits.TrimOut, 6);
                Assert.Equal(3, s.Take.Parts.Count);
            }
        }

        [Fact]
        public async Task ASplitTakeDraws()
        {
            using var data = new ScratchData();
            string path = SaveSession(data.TakesDir);
            await HeadlessUi.RunAsync(async () =>
            {
                using var host = data.NewHost(new AvaloniaUiDispatcher());
                var window = new MainWindow(new ShellViewModel(host)) { Width = 1400, Height = 860 };
                window.Show();
                var shell = (ShellViewModel)window.DataContext;
                Assert.True(await HeadlessUi.WaitForAsync(() => shell.Library.Items.Count == 1));
                Assert.True(await host.Session.OpenAsync(path));
                shell.Takes.InspectorTab = TakesWorkspaceViewModel.TakeTab;
                Assert.True(await HeadlessUi.WaitForAsync(() => host.Session.Solve == SolveState.Done, 60000));
                Assert.Equal(2, await host.Parts.SplitAtPausesAsync(new MotionPauses.Options { MinPart = 10 }));
                host.Clock.Playhead = 10; // inside the first part, while the second one is selected
                shell.Takes.Timeline.SelectPart(host.Session.Take.Parts[1].Id);
                host.Clock.Playhead = 10;
                await HeadlessUi.SettleAsync(150);
                Assert.Equal(3, shell.Library.Items.Count);
                Assert.True(shell.Library.Items[1].IsPlayheadPart);
                Assert.True(shell.Library.Items[2].IsSelectedPart);
                Assert.NotNull(HeadlessUi.Capture(window, "take-split"));

                shell.Library.Selected = shell.Library.Items[2];
                Assert.True(await HeadlessUi.WaitForAsync(() => host.Session.Take?.PartId != null &&
                                                                host.Session.Solve == SolveState.Done, 60000));
                await HeadlessUi.SettleAsync(150);
                Assert.True(shell.Takes.Inspector.IsPart);
                Assert.Equal("PART 2 OF 2", shell.Takes.Inspector.ScopeText);
                Assert.Equal("of Session", shell.Takes.Inspector.WholeTakeLink);
                Assert.NotNull(HeadlessUi.Capture(window, "take-part-open"));
                window.Close();
            });
        }

        [Fact]
        public async Task PartsAreMadeAndMovedByHandWithoutOverlapping()
        {
            var (data, ui, host) = Start();
            using (data)
            using (host)
            {
                var s = host.Session;
                var parts = host.Parts;
                string path = SaveSession(data.TakesDir);
                var library = new LibraryViewModel(host);
                Assert.True(ui.WaitFor(() => library.Items.Count == 1), "the take was not listed");
                Assert.True(await s.OpenAsync(path));
                double end = Math.Round(s.Take.Duration, 3);
                (double, double)[] Ranges() =>
                    s.Take.Parts.Select(p => (Math.Round(p.Start, 3), Math.Round(p.End(s.Take.Duration), 3))).ToArray();

                // without parts the take is its own part: Start moves its trim
                Assert.True(parts.SetEdge(10, true));
                Assert.Equal(10, s.Take.Edits.TrimIn, 6);
                Assert.Empty(s.Take.Parts);
                Assert.False(parts.NewPart(20)); // inside the take
                Assert.True(parts.NewPart(5)); // before its start: two parts, the take takes in both
                Assert.Equal(new[] { (0.0, 10.0), (10.0, end) }, Ranges());
                Assert.Equal(0, s.Take.Edits.TrimIn, 6);
                Assert.Equal(new[] { "Session Part 1", "Session Part 2" }, s.Take.Parts.Select(p => p.Name).ToArray());

                Assert.True(parts.SplitAt(30));
                // Start and End of the whole take trim the take and keep its parts
                Assert.True(parts.SetEdge(12, true));
                Assert.Equal(12, s.Take.Edits.TrimIn, 6);
                Assert.Equal(new[] { (0.0, 10.0), (10.0, 30.0), (30.0, end) }, Ranges());
                s.Undo();
                Assert.Equal(0, s.Take.Edits.TrimIn, 6);
                Assert.True(parts.MoveEdge(s.Take.Parts[1].Id, true, 11));
                Assert.True(parts.MoveEdge(s.Take.Parts[1].Id, false, 25));
                Assert.Equal(new[] { (0.0, 10.0), (11.0, 25.0), (30.0, end) }, Ranges());
                Assert.False(parts.NewPart(20)); // inside a part
                Assert.True(parts.NewPart(27)); // fills 25..30
                Assert.Equal(new[] { (0.0, 10.0), (11.0, 25.0), (25.0, 30.0), (30.0, end) }, Ranges());
                Assert.True(parts.MoveEdge(s.Take.Parts[1].Id, false, 50)); // stops at its neighbour
                Assert.Equal(25, s.Take.Parts[1].End(end), 6);

                // the selected part and the part under the playhead are told apart
                host.Clock.Playhead = 27;
                string under = s.Take.Parts[2].Id, picked = s.Take.Parts[0].Id;
                Assert.Equal(under, parts.UnderPlayhead);
                Assert.Null(parts.Selected);
                var timeline = new TimelineViewModel(s, host.Clock, ui, parts);
                timeline.SelectPart(picked);
                Assert.Equal(picked, parts.Selected);
                Assert.Equal(picked, parts.Current);
                Assert.Equal(0, timeline.SelectionStart, 6);
                Assert.Equal(10, timeline.SelectionEnd, 6);
                var rows = library.Items.Where(i => i.IsPart).ToList();
                Assert.Equal(picked, rows.Single(i => i.IsSelectedPart).PartId);
                Assert.Equal(under, rows.Single(i => i.IsPlayheadPart).PartId);
                Assert.True(parts.SetEdge(27, false)); // a selected part is not trimmed until it is opened
                Assert.Equal(10, s.Take.Parts[0].End(end), 6);
                Assert.Equal(27, s.Take.Edits.TrimOut, 6);
                s.Undo();
                Assert.True(parts.MoveEdge(picked, false, 27)); // only up to its neighbour
                Assert.Equal(11, s.Take.Parts[0].End(end), 6);
                Assert.True(parts.MoveEdge(picked, false, 5));
                Assert.Equal(5, s.Take.Parts[0].End(end), 6);
                Assert.Equal(5, timeline.SelectionEnd, 6); // the selection follows the part
                timeline.ClearSelection();
                Assert.Null(parts.Selected);

                // a drag on the Parts lane is one undo step that does not solve
                Assert.True(await s.WhenSolvedWith(ui));
                int steps = s.History.UndoCount;
                timeline.BeginPartDrag(s.Take.Parts[3].Id, true);
                timeline.DragPartEdge(33);
                timeline.DragPartEdge(35);
                timeline.EndPartDrag();
                Assert.Equal(35, s.Take.Parts[3].Start, 6);
                Assert.Equal(steps + 1, s.History.UndoCount);
                Assert.Equal(SolveState.Done, s.Solve);
                s.Undo();
                Assert.Equal(30, s.Take.Parts[3].Start, 6);

                // Delete part: the part being worked on, as an undo step
                host.Clock.Playhead = 27;
                string doomed = parts.Current;
                Assert.True(await parts.RemoveCurrentAsync());
                Assert.DoesNotContain(s.Take.Parts, p => p.Id == doomed);
                Assert.Equal(3, s.Take.Parts.Count);
                s.Undo();
                Assert.Equal(4, s.Take.Parts.Count);

                // from an open part: the whole take opens without it
                string first = s.Take.Parts[0].Id;
                Assert.True(await s.OpenAsync(path, false, first));
                Assert.True(await parts.RemoveCurrentAsync());
                Assert.Null(s.Take.PartId);
                Assert.DoesNotContain(s.Take.Parts, p => p.Id == first);

                parts.RemoveAll();
                Assert.Empty(s.Take.Parts);
            }
        }

        [Fact]
        public async Task PartsAndTakesAreRenamedInTheLibrary()
        {
            var (data, ui, host) = Start();
            using (data)
            using (host)
            {
                var s = host.Session;
                string path = SaveSession(data.TakesDir);
                var library = new LibraryViewModel(host);
                Assert.True(ui.WaitFor(() => library.Items.Count == 1), "the take was not listed");
                Assert.True(await s.OpenAsync(path));
                Assert.True(host.Parts.SplitAt(30));
                Assert.True(ui.WaitFor(() => library.Items.Count == 3), "the parts were not listed");
                Assert.True(library.Items[0].IsOpen);

                var row = library.Items[2];
                library.RenameCommand.Execute(row);
                Assert.True(row.IsRenaming);
                Assert.Equal("Session Part 2", row.EditName);
                row.EditName = "  Second dance ";
                await library.CommitRenameAsync(row);
                Assert.False(row.IsRenaming);
                Assert.Equal("Second dance", s.Take.Parts[1].Name);
                Assert.Equal("Second dance", library.Items[2].Name);
                s.Undo();
                Assert.Equal("Session Part 2", s.Take.Parts[1].Name);
                s.Redo();

                library.RenameCommand.Execute(library.Items[0]);
                library.Items[0].EditName = "Evening";
                await library.CommitRenameAsync(library.Items[0]);
                Assert.Equal("Evening", s.Take.Name);
                Assert.False(s.Dirty); // saved, and its file follows the name
                Assert.Equal("Evening.vrmr", Path.GetFileName(s.Take.FilePath));
                path = s.Take.FilePath;

                // a take that is not open: its file
                Assert.True(await s.SaveAsync());
                s.Close();
                string first = RecordingIO.Load(path).Parts[0].Id;
                Assert.True(await host.Parts.RenameAsync(path, first, "Warm-up"));
                Assert.Equal("Warm-up", RecordingIO.Load(path).Parts[0].Name);
            }
        }

        [Fact]
        public async Task ASelectedStretchBecomesAPartAndItsNeighboursMakeRoom()
        {
            var (data, ui, host) = Start();
            using (data)
            using (host)
            {
                var s = host.Session;
                var parts = host.Parts;
                string path = SaveSession(data.TakesDir);
                Assert.True(await s.OpenAsync(path));
                double end = Math.Round(s.Take.Duration, 3);
                (double, double)[] Ranges() =>
                    s.Take.Parts.Select(p => (Math.Round(p.Start, 3), Math.Round(p.End(s.Take.Duration), 3))).ToArray();

                // a take without parts is its own part: split around the stretch
                string id = await parts.NewPartFromAsync(10, 20);
                Assert.Equal(new[] { (0.0, 10.0), (10.0, 20.0), (20.0, end) }, Ranges());
                Assert.Equal(id, s.Take.Parts[1].Id);
                Assert.Equal(new[] { "Session Part 1", "Session Part 2", "Session Part 3" }, s.Take.Parts.Select(p => p.Name).ToArray());

                // over two parts: the one before ends, the one after starts later
                await parts.NewPartFromAsync(15, 30);
                Assert.Equal(new[] { (0.0, 10.0), (10.0, 15.0), (15.0, 30.0), (30.0, end) }, Ranges());

                // inside a part: it is split around it
                await parts.NewPartFromAsync(40, 50);
                Assert.Equal(new[] { (0.0, 10.0), (10.0, 15.0), (15.0, 30.0), (30.0, 40.0), (40.0, 50.0), (50.0, end) },
                    Ranges());
                s.Undo();
                Assert.Equal(4, s.Take.Parts.Count);
                Assert.Null(await parts.NewPartFromAsync(5, 5.5)); // too short
            }
        }

        [Fact]
        public async Task ATakeIsNeverSplitIntoOnePart()
        {
            var (data, ui, host) = Start();
            using (data)
            using (host)
            {
                var s = host.Session;
                string path = SaveSession(data.TakesDir);
                Assert.True(await s.OpenAsync(path));
                Assert.True(host.Parts.SplitAt(30));
                string[] ids = s.Take.Parts.Select(p => p.Id).ToArray();

                // removing one of two parts of the open take: the take becomes the other
                Assert.True(await host.Parts.RemoveAsync(path, ids[0]));
                Assert.Empty(s.Take.Parts);
                Assert.Equal(30, s.Take.Edits.TrimIn, 6);
                s.Undo();
                Assert.Equal(2, s.Take.Parts.Count);
                Assert.Equal(0, s.Take.Edits.TrimIn, 6);
                Assert.True(await s.SaveAsync());

                // a file that holds one part (an older version made those) opens as the take
                var file = RecordingIO.Load(path);
                file.Parts = file.Parts.Take(1).ToList();
                RecordingIO.Save(file, path);
                var library = new LibraryViewModel(host);
                Assert.True(await s.OpenAsync(path, true, ids[0]));
                Assert.Null(s.Take.PartId);
                Assert.Empty(s.Take.Parts);
                Assert.Equal(30, s.Take.Edits.TrimOut, 6);
                Assert.True(ui.WaitFor(() => library.Items.Count == 1 && !library.Items[0].HasParts),
                    "a single part was listed");
            }
        }

        [Fact]
        public async Task LoopStaysInThePartBeingWorkedOn()
        {
            var (data, ui, host) = Start();
            using (data)
            using (host)
            {
                var s = host.Session;
                var takes = new TakesWorkspaceViewModel(host) { Loop = true };
                string path = SaveSession(data.TakesDir);
                Assert.True(await s.OpenAsync(path));
                Assert.True(await s.WhenSolvedWith(ui));
                Assert.True(host.Parts.SplitAt(30));
                host.Clock.Seek(25, s.Take.Duration);
                takes.TogglePlayCommand.Execute(null);
                for (int i = 0; i < 80; i++) takes.OnFrameTick(TimeSpan.FromSeconds(0.1)); // 8 s from 25 s
                Assert.True(host.Clock.Playing);
                Assert.InRange(host.Clock.Playhead, 0, 30); // looped back into the first part

                takes.Loop = false;
                host.Clock.Seek(25, s.Take.Duration); // pauses
                takes.TogglePlayCommand.Execute(null);
                for (int i = 0; i < 80; i++) takes.OnFrameTick(TimeSpan.FromSeconds(0.1));
                Assert.True(host.Clock.Playhead > 30); // plays on into the next part
            }
        }

        [Fact]
        public async Task EveryPartOrTheCurrentOneIsExportedToFilesOfItsOwn()
        {
            var (data, ui, host) = Start();
            using (data)
            using (host)
            {
                var s = host.Session;
                var notes = new ExportFormat
                {
                    Id = "notes", Title = "Notes", Description = "A text file.", Group = ExportGroup.Main,
                    State = ExportState.InUiState("export.test.notes"),
                    Apply = job => job.Writers.Add(part => part.PathFor("_notes.txt"))
                };
                var export = new ExportService(host.SettingsStore, host.UiState, s, host.Avatars, host.Status, ui,
                    new[] { notes }, host.Parts);
                export.SetOn(notes, true);
                string folder = Path.Combine(data.Root, "Out");
                Assert.True(export.Folders.SetExportDir(folder, out _));
                string path = SaveSession(data.TakesDir);
                Assert.True(await s.OpenAsync(path));
                Assert.True(await s.WhenSolvedWith(ui));
                Assert.True(host.Parts.SplitAt(30));

                async Task<ExportResult> Run()
                {
                    var running = export.ExportAsync();
                    Assert.True(ui.WaitFor(() => running.IsCompleted, 60000), "the export did not finish");
                    return await running;
                }

                export.PartsChoice = 2;
                var all = await Run();
                Assert.True(all.Exported, all.Message);
                Assert.Equal(new[] { "Session Part 1_notes.txt", "Session Part 2_notes.txt" },
                    all.Files.Select(Path.GetFileName).OrderBy(n => n).ToArray());

                export.PartsChoice = 1;
                host.Clock.Seek(40, s.Take.Duration);
                var one = await Run();
                Assert.True(one.Exported, one.Message);
                Assert.Equal("Session Part 2_notes.txt", Path.GetFileName(one.Files.Single()));

                host.Clock.Seek(0.1, s.Take.Duration);
                host.Parts.Select(null);
                Assert.True(host.Parts.MoveEdge(s.Take.Parts[0].Id, true, 2)); // the first part starts at 2 s: nothing at 0.5 s
                host.Clock.Seek(0.5, s.Take.Duration);
                var none = await Run();
                Assert.False(none.Exported);
                Assert.Contains("No part", none.Message);
            }
        }

        [Fact]
        public async Task RemovingAPartKeepsTheTakeAndItsOtherParts()
        {
            var (data, ui, host) = Start();
            using (data)
            using (host)
            {
                var s = host.Session;
                string path = SaveSession(data.TakesDir);
                Assert.True(await s.OpenAsync(path));
                Assert.True(host.Parts.SplitAt(20));
                Assert.True(host.Parts.SplitAt(40));
                Assert.True(await s.SaveAsync());
                string[] ids = s.Take.Parts.Select(p => p.Id).ToArray();

                // the open part is closed before it goes, and the whole take opens
                Assert.True(await s.OpenAsync(path, false, ids[0]));
                Assert.True(await host.Parts.RemoveAsync(path, ids[0]));
                Assert.Null(s.Take.PartId);
                var file = RecordingIO.Load(path);
                Assert.Equal(new[] { ids[1], ids[2] }, file.Parts.Select(p => p.Id).ToArray());
                Assert.True(file.Streams.Count == 3 && file.Streams[0].Count > 1000);

                // the open whole take: an edit like any other; the last part left becomes the take
                Assert.True(await host.Parts.RemoveAsync(path, ids[1]));
                Assert.Empty(s.Take.Parts);
                Assert.Equal(40, s.Take.Edits.TrimIn, 6);
                Assert.True(s.Dirty);

                // a part that is gone opens the whole take
                Assert.True(await s.OpenAsync(path, true, ids[0]));
                Assert.Null(s.Take.PartId);
            }
        }
    }

    static class SessionWaits
    {
        public static Task<bool> WhenSolvedWith(this TakeSession s, ManualDispatcher ui)
        {
            var task = s.WhenSolved();
            Assert.True(ui.WaitFor(() =>
            {
                if (s.Solve == SolveState.Waiting) ui.Advance(TakeSession.SolveDelay.TotalSeconds + 0.05);
                return task.IsCompleted;
            }, 30000), "the solve did not finish");
            return task;
        }
    }
}
