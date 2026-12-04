using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace VRMR.App.Services
{
    /// <summary>
    ///     The parts of the open take: splitting it at its pauses or at the playhead, making a part by hand, moving a
    ///     part's start and end, and removing parts. A part is an edit list saved in its take's file: the recorded data
    ///     is never copied or changed, and the whole take stays as it was. Parts do not overlap. A take is never split
    ///     into one part: without parts the take is its own part, its trims being the part's start and end.
    /// </summary>
    public sealed class TakeParts
    {
        /// <summary>A split leaves at least this much on each side, and a part is at least this long (s).</summary>
        public const double SplitMargin = 1;

        readonly PlaybackClock _clock;
        readonly TakeLibrary _library;
        readonly TakeSession _session;
        readonly StatusService _status;

        public TakeParts(TakeSession session, TakeLibrary library, StatusService status, PlaybackClock clock)
        {
            _session = session;
            _library = library;
            _status = status;
            _clock = clock;
            clock.PlayheadChanged += SyncCurrent;
            session.TakeChanged += () =>
            {
                _picked = null;
                SyncCurrent();
            };
            session.EditsChanged += what => SyncCurrent();
        }

        string _picked;

        /// <summary>The selected part: the open part, else the one picked on the timeline's Parts lane (null: none).</summary>
        public string Selected { get; private set; }

        /// <summary>The part under the playhead (the open part in a part view; null: none).</summary>
        public string UnderPlayhead { get; private set; }

        /// <summary>The part being worked on (Start, End, Loop, Export): the selected one, else the one under the playhead.</summary>
        public string Current => Selected ?? UnderPlayhead;

        /// <summary>Raised when <see cref="Selected" /> or <see cref="UnderPlayhead" /> changed.</summary>
        public event Action CurrentChanged;

        /// <summary>Selects a part of the open whole take (null: none).</summary>
        public void Select(string id)
        {
            _picked = id;
            SyncCurrent();
        }

        void SyncCurrent()
        {
            var rec = _session.Take;
            string selected = rec?.Whole != null ? rec.PartId : Has(rec, _picked) ? _picked : null;
            string under = PartAt(rec, _clock.Playhead);
            if (selected == Selected && under == UnderPlayhead) return;
            Selected = selected;
            UnderPlayhead = under;
            CurrentChanged?.Invoke();
        }

        static bool Has(Recording rec, string id)
        {
            if (rec == null || id == null) return false;
            foreach (var p in rec.Parts)
                if (p.Id == id)
                    return true;
            return false;
        }

        /// <summary>The open part of a part view, else the part of the take at a time (the later one where two meet).</summary>
        public static string PartAt(Recording rec, double t)
        {
            if (rec == null) return null;
            if (rec.Whole != null) return rec.PartId;
            string found = null;
            foreach (var p in rec.Parts)
                if (t >= p.Start && t <= p.End(rec.Duration))
                    found = p.Id;
            return found;
        }

        /// <summary>
        ///     The parts of the open take's file with their ranges in source seconds, in time order; the open part with its
        ///     trims as they are now.
        /// </summary>
        static List<(TakePart Part, double Start, double End)> Ranges(Recording rec)
        {
            return rec.Parts.Select(p =>
            {
                var r = p.Id == rec.PartId ? new TakePart { Id = p.Id, Name = rec.Name, Edits = rec.Edits } : p;
                return (Part: p, r.Start, End: r.End(rec.Duration));
            }).OrderBy(r => r.Start).ToList();
        }

        /// <summary>The kept range of the whole take (its trims), in source seconds.</summary>
        static (double Lo, double Hi) Kept(Recording rec)
        {
            var whole = rec.Whole ?? rec;
            var segs = whole.Edits.Segments(whole.Duration);
            return segs.Count == 0 ? (0, whole.Duration) : (segs[0][0], segs[segs.Count - 1][1]);
        }

        static EditList WholeEdits(Recording rec)
        {
            return (rec.Whole ?? rec).Edits;
        }

        // ------------------------------------------------------------------------------------------ splitting

        /// <summary>
        ///     Replaces the open take's parts with its stretches of motion between pauses. Returns the number of parts made
        ///     (none when the take holds a single stretch of motion).
        /// </summary>
        public async Task<int> SplitAtPausesAsync(MotionPauses.Options options)
        {
            var rec = _session.Take;
            if (rec == null) return 0;
            if (rec.Whole != null)
            {
                _status.Info("Open the whole take to split it at its pauses.");
                return 0;
            }

            var edits = rec.Edits;
            List<double[]> ranges;
            try
            {
                ranges = await Task.Run(() =>
                {
                    lock (rec.Sync)
                        return MotionPauses.Parts(edits, rec.Duration,
                            MotionPauses.Pauses(MotionPauses.Activity(rec), options), options);
                });
            }
            catch (Exception ex)
            {
                AppLog.Error("Split at pauses: " + ex);
                _status.Notify("Could not split the take: " + ex.Message, StatusKind.Error);
                return 0;
            }

            if (_session.Take != rec) return 0;
            if (ranges.Count < 2)
            {
                _status.Info(ranges.Count == 0
                    ? $"No stretch of motion of {options.MinPart:0} s or longer was found."
                    : $"No pause of {options.MinPause:0.#} s or longer between moves: the take stays whole.");
                return 0;
            }

            _session.SetParts(ranges.Select((r, i) => Make(rec, edits, r[0], r[1], TakePart.NameFor(rec.Name, i + 1))).ToList());
            _status.Info($"Split into {ranges.Count} parts, listed under the take. Undo takes them back.");
            return ranges.Count;
        }

        /// <summary>
        ///     Splits the part under <paramref name="t" /> in two there: the open part, a part of the open take, or the whole
        ///     take when it has no parts yet.
        /// </summary>
        public bool SplitAt(double t)
        {
            var rec = _session.Take;
            if (rec == null) return false;
            double dur = rec.Duration;
            var parts = rec.Parts;
            if (rec.Whole != null)
            {
                var self = new TakePart { Id = rec.PartId, Name = rec.Name, Edits = rec.Edits };
                if (!Inside(self, t, dur)) return false;
                var rest = Make(rec, rec.Edits, t, self.End(dur), SplitName(rec.Whole, rec.Name));
                using (_session.Gesture())
                {
                    _session.Edit("trimOut", e => e.TrimOut = t);
                    var next = parts.ToList();
                    int at = next.FindIndex(p => p.Id == rec.PartId);
                    next.Insert(at < 0 ? next.Count : at + 1, rest);
                    _session.SetParts(next);
                }

                return true;
            }

            if (parts.Count == 0)
            {
                var whole = new TakePart { Edits = rec.Edits };
                if (!Inside(whole, t, dur)) return false;
                _session.SetParts(new List<TakePart>
                {
                    Make(rec, rec.Edits, whole.Start, t, TakePart.NameFor(rec.Name, 1)),
                    Make(rec, rec.Edits, t, whole.End(dur), TakePart.NameFor(rec.Name, 2))
                });
                return true;
            }

            int i = parts.FindIndex(p => t > p.Start && t < p.End(dur));
            if (i < 0)
            {
                _status.Info("Move the playhead into a part to split it there.");
                return false;
            }

            var part = parts[i];
            if (!Inside(part, t, dur)) return false;
            var list = parts.ToList();
            list[i] = WithRange(part, part.Start, t, dur);
            list.Insert(i + 1, Make(rec, part.Edits, t, part.End(dur), SplitName(rec, part.Name)));
            _session.SetParts(list);
            return true;
        }

        bool Inside(TakePart part, double t, double duration)
        {
            if (t >= part.Start + SplitMargin && t <= part.End(duration) - SplitMargin) return true;
            _status.Info($"Move the playhead at least {SplitMargin:0} s inside the part to split it there.");
            return false;
        }

        // ------------------------------------------------------------------------------------------ parts by hand

        /// <summary>
        ///     Makes a part of the stretch without parts around <paramref name="t" />: from the end of the part before it
        ///     (or the take's start) to the start of the part after it (or the take's end). Split it or move its start and
        ///     end from there. A take without parts is its own part: a new part outside its trims makes it two parts, and
        ///     the take's trims then take in both.
        /// </summary>
        public bool NewPart(double t)
        {
            var rec = _session.Take;
            if (rec == null) return false;
            if (rec.Whole == null && rec.Parts.Count == 0) return NewSecondPart(rec, t);
            var ranges = Ranges(rec);
            var (lo, hi) = Kept(rec);
            if (ranges.Any(r => t > r.Start && t < r.End))
            {
                _status.Info("The playhead is in a part: move it between parts to make a new part there.");
                return false;
            }

            double a = Math.Max(lo, ranges.Where(r => r.End <= t).Select(r => r.End).DefaultIfEmpty(lo).Max()),
                b = Math.Min(hi, ranges.Where(r => r.Start >= t).Select(r => r.Start).DefaultIfEmpty(hi).Min());
            if (b - a < SplitMargin)
            {
                _status.Info("There is no gap between parts at the playhead.");
                return false;
            }

            var part = Make(rec, WholeEdits(rec), a, b, NewName(rec.Whole ?? rec));
            var starts = ranges.ToDictionary(r => r.Part.Id, r => r.Start);
            starts[part.Id] = a;
            _session.SetParts(rec.Parts.Append(part).OrderBy(p => starts[p.Id]).ToList());
            _status.Info($"Made {part.Name}: {TimeText.Format(a, false)} – {TimeText.Format(b, false)}");
            return true;
        }

        /// <summary>
        ///     Makes the stretch a..b a part. Parts it reaches into make room: they end before it or start after it, and a
        ///     part it lies inside is split around it. A take without parts is its own part first. The take's trims take
        ///     in every part. An open part makes way for its whole take. Returns the new part's id, or null.
        /// </summary>
        public async Task<string> NewPartFromAsync(double a, double b)
        {
            var rec = _session.Take;
            if (rec == null) return null;
            if (b - a < SplitMargin)
            {
                _status.Info($"Select at least {SplitMargin:0} s on the timeline to make it a part.");
                return null;
            }

            if (rec.Whole != null)
            {
                if (rec.FilePath == null || !await _session.OpenAsync(rec.FilePath)) return null;
                rec = _session.Take;
                if (rec?.Whole != null) return null;
            }

            double dur = rec.Duration;
            a = Math.Max(0, a);
            b = Math.Min(dur, b);
            bool own = rec.Parts.Count == 0;
            var (lo, hi) = Kept(rec);
            var ranges = own
                ? new List<(TakePart Part, double Start, double End)>
                    { (new TakePart { Id = TakePart.NewId(), Name = rec.Name, Edits = rec.Edits }, lo, hi) }
                : Ranges(rec);
            var list = new List<TakePart>();
            foreach (var (part, start, end) in ranges)
            {
                if (end <= a || start >= b)
                {
                    list.Add(own ? WithRange(part, start, end, dur) : part);
                    continue;
                }

                if (a - start >= SplitMargin) list.Add(WithRange(part, start, a, dur));
                if (end - b >= SplitMargin)
                {
                    var after = WithRange(part, b, end, dur);
                    if (a - start >= SplitMargin)
                    {
                        after.Id = TakePart.NewId();
                        after.Name = SplitName(rec, part.Name);
                    }

                    list.Add(after);
                }
            }

            var made = Make(rec, rec.Edits, a, b, NewName(rec));
            list.Add(made);
            list = list.OrderBy(p => p.Start).ToList();
            if (list.Count < 2)
            {
                _status.Info("That selection is the whole take already.");
                return null;
            }

            if (own)
                for (int i = 0; i < list.Count; i++)
                    list[i].Name = TakePart.NameFor(rec.Name, i + 1);
            double first = Math.Min(lo, list[0].Start), last = Math.Max(hi, list.Max(p => p.End(dur)));
            using (_session.Gesture())
            {
                if (first < lo || last > hi)
                    _session.Edit("trim", e =>
                    {
                        e.TrimIn = first;
                        e.TrimOut = last >= dur - 1e-3 ? -1 : last;
                    });
                _session.SetParts(list);
            }

            _status.Info($"Made {made.Name}: {TimeText.Format(a, false)} – {TimeText.Format(b, false)}");
            return made.Id;
        }

        bool NewSecondPart(Recording rec, double t)
        {
            var (lo, hi) = Kept(rec);
            double dur = rec.Duration;
            if (t > lo && t < hi)
            {
                _status.Info("The playhead is in the take: move it before its start or after its end to make another part there.");
                return false;
            }

            double a = t <= lo ? 0 : hi, b = t <= lo ? lo : dur;
            if (b - a < SplitMargin)
            {
                _status.Info("There is no room outside the take's trims at the playhead.");
                return false;
            }

            var own = Make(rec, rec.Edits, lo, hi, "");
            var added = Make(rec, rec.Edits, a, b, "");
            var list = new[] { own, added }.OrderBy(p => p.Start).ToList();
            for (int i = 0; i < list.Count; i++) list[i].Name = TakePart.NameFor(rec.Name, i + 1);
            double first = Math.Min(lo, a), last = Math.Max(hi, b);
            using (_session.Gesture())
            {
                _session.Edit("trim", e =>
                {
                    e.TrimIn = first;
                    e.TrimOut = last >= dur - 1e-3 ? -1 : last;
                });
                _session.SetParts(list);
            }

            _status.Info($"Made {added.Name}: {TimeText.Format(a, false)} – {TimeText.Format(b, false)}");
            return true;
        }

        /// <summary>
        ///     The name of a split part's second piece: the next part number when the part has a made name, else its
        ///     name with "(2)".
        /// </summary>
        static string SplitName(Recording whole, string name)
        {
            return name.StartsWith(TakePart.NameFor(whole.Name, 0)[..^1], StringComparison.Ordinal)
                ? NewName(whole)
                : name + " (2)";
        }

        static string NewName(Recording whole)
        {
            for (int n = whole.Parts.Count + 1; ; n++)
            {
                string name = TakePart.NameFor(whole.Name, n);
                if (whole.Parts.All(p => p.Name != name)) return name;
            }
        }

        /// <summary>
        ///     Starts (or ends) what is being edited at <paramref name="t" />: the open part (its trims, never past its
        ///     neighbours), else the take (its trims). Trimming the whole take leaves its parts as they are.
        /// </summary>
        public bool SetEdge(double t, bool start)
        {
            var rec = _session.Take;
            if (rec == null) return false;
            if (rec.Whole != null) return MoveEdge(rec.PartId, start, t);
            TrimTake(rec, t, start);
            return true;
        }

        /// <summary>Opens a part of the open take's file for editing (the take is saved first); null opens the whole take.</summary>
        public async Task<bool> EditAsync(string id)
        {
            var rec = _session.Take;
            string path = (rec?.Whole ?? rec)?.FilePath;
            if (path == null)
            {
                _status.Info("Save the take first to edit its parts one by one.");
                return false;
            }

            return await _session.OpenAsync(path, false, id);
        }

        /// <summary>The take's own start (or end) at <paramref name="t" />: its trim.</summary>
        void TrimTake(Recording rec, double t, bool start)
        {
            double dur = rec.Duration, tin = Math.Max(0, rec.Edits.TrimIn),
                tout = rec.Edits.TrimOut < 0 ? dur : rec.Edits.TrimOut;
            if (start) _session.Edit("trimIn", e => e.TrimIn = Math.Max(0, Math.Min(t, tout - 0.05)));
            else
                _session.Edit("trimOut", e =>
                {
                    e.TrimOut = Math.Max(t, tin + 0.05);
                    if (e.TrimOut >= dur - 1e-3) e.TrimOut = -1;
                });
        }

        /// <summary>
        ///     Moves the start (or end) of one part to <paramref name="t" />, kept at least <see cref="SplitMargin" /> long
        ///     and between its neighbours. The open part's start and end are its trims (it solves again); another part's
        ///     move is a parts edit (no solve). <paramref name="what" /> names the change for listeners: "partEdge" while
        ///     a drag goes on, so the library waits for its end.
        /// </summary>
        public bool MoveEdge(string id, bool start, double t, string what = "parts")
        {
            var rec = _session.Take;
            if (rec == null) return false;
            var ranges = Ranges(rec);
            int i = ranges.FindIndex(r => r.Part.Id == id);
            if (i < 0) return false;
            var (lo, hi) = Kept(rec);
            double prev = i > 0 ? Math.Max(lo, ranges[i - 1].End) : lo,
                next = i < ranges.Count - 1 ? Math.Min(hi, ranges[i + 1].Start) : hi;
            var (_, a, b) = ranges[i];
            if (start) a = Math.Max(prev, Math.Min(t, b - SplitMargin));
            else b = Math.Min(next, Math.Max(t, a + SplitMargin));
            if (b - a < SplitMargin) return false;

            double dur = rec.Duration;
            if (id == rec.PartId)
            {
                double edge = start ? a : b;
                _session.Edit(start ? "trimIn" : "trimOut", e =>
                {
                    if (start) e.TrimIn = edge;
                    else e.TrimOut = edge >= dur - 1e-3 ? -1 : edge;
                }, what == "parts");
                return true;
            }

            _session.SetParts(rec.Parts.Select(p => p.Id == id ? WithRange(p, a, b, dur) : p).ToList(), what);
            return true;
        }

        /// <summary>
        ///     Deletes the part being worked on (the selected one, else the one under the playhead). An open part makes way
        ///     for its whole take first. Undo brings the part back.
        /// </summary>
        public async Task<bool> RemoveCurrentAsync()
        {
            var rec = _session.Take;
            string id = Current;
            if (rec == null || id == null)
            {
                _status.Info("Select a part on the timeline's Parts lane, or move the playhead into one, to delete it.");
                return false;
            }

            string name = (rec.Whole ?? rec).Parts.Find(p => p.Id == id)?.Name ?? rec.Name;
            if (rec.Whole != null)
            {
                if (rec.FilePath == null || !await _session.OpenAsync(rec.FilePath)) return false;
                rec = _session.Take;
                if (rec?.Whole != null) return false;
            }

            RemoveFromOpen(rec, id);
            _status.Info($"Deleted {name}. Undo brings it back.");
            return true;
        }

        /// <summary>Removes a part of the open whole take; when one part is left the take becomes that part.</summary>
        void RemoveFromOpen(Recording whole, string id)
        {
            var rest = whole.Parts.Where(p => p.Id != id).ToList();
            if (rest.Count != 1)
            {
                _session.SetParts(rest);
                return;
            }

            using (_session.Gesture())
            {
                _session.Edit("trim", e => TakeRange(e, rest[0].Edits));
                _session.SetParts(new List<TakePart>());
            }
        }

        /// <summary>
        ///     Renames a part. When its take is open it is an edit like any other (the open part's own name); else the
        ///     take's file is rewritten with the new name.
        /// </summary>
        public async Task<bool> RenameAsync(string path, string id, string name)
        {
            var open = _session.Take;
            if (open?.FilePath != null && string.Equals(open.FilePath, path, StringComparison.OrdinalIgnoreCase))
            {
                if (open.PartId == id) _session.SetName(name);
                else _session.SetParts(open.Parts.Select(p => p.Id == id
                    ? new TakePart { Id = p.Id, Name = name, Notes = p.Notes, Edits = p.Edits }
                    : p).ToList(), "partName");
                return true;
            }

            try
            {
                await Task.Run(() =>
                {
                    var rec = RecordingIO.Load(path);
                    rec.Parts = rec.Parts.Select(p => p.Id == id
                        ? new TakePart { Id = p.Id, Name = name, Notes = p.Notes, Edits = p.Edits }
                        : p).ToList();
                    RecordingIO.Save(rec, path);
                });
                _library.Refresh();
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Error("Rename part: " + ex);
                _status.Notify($"Could not rename the part: {ex.Message}", StatusKind.Error);
                return false;
            }
        }

        /// <summary>Removes every part of the open (whole) take; undo brings them back.</summary>
        public void RemoveAll()
        {
            var rec = _session.Take;
            if (rec == null || rec.Whole != null || rec.Parts.Count == 0) return;
            _session.SetParts(new List<TakePart>());
            _status.Info("Removed the parts of this take. Undo brings them back.");
        }

        /// <summary>
        ///     A take with a single part left is that part: the take gets the part's start, end and cuts, and the part
        ///     goes. True when it changed the take.
        /// </summary>
        public static bool Collapse(Recording whole)
        {
            if (whole.Whole != null || whole.Parts.Count != 1) return false;
            var edits = whole.Edits.Clone();
            TakeRange(edits, whole.Parts[0].Edits);
            whole.Edits = edits;
            whole.Parts = new List<TakePart>();
            return true;
        }

        static void TakeRange(EditList to, EditList from)
        {
            to.TrimIn = from.TrimIn;
            to.TrimOut = from.TrimOut;
            to.Cuts = from.Cuts.Select(c => (double[])c.Clone()).ToList();
        }

        /// <summary>A copy of a part over source seconds a..b.</summary>
        static TakePart WithRange(TakePart part, double a, double b, double duration)
        {
            var e = part.Edits.Clone();
            e.TrimIn = a;
            e.TrimOut = b >= duration - 1e-3 ? -1 : b;
            return new TakePart { Id = part.Id, Name = part.Name, Notes = part.Notes, Edits = e };
        }

        /// <summary>A part over source seconds a..b, with the given edits' other settings and the cuts inside it.</summary>
        static TakePart Make(Recording rec, EditList edits, double a, double b, string name)
        {
            var e = edits.Clone();
            e.TrimIn = a;
            e.TrimOut = b >= rec.Duration - 1e-3 ? -1 : b;
            e.Cuts = e.Cuts.Where(c => c[1] > a && c[0] < b).ToList();
            return new TakePart { Id = TakePart.NewId(), Name = name, Edits = e };
        }

        // ------------------------------------------------------------------------------------------ removing

        /// <summary>
        ///     Removes a part from a take. The take keeps its recording and its other parts; when one part is left, the
        ///     take becomes that part. When the whole take is open the removal is an edit like any other, saved with the
        ///     take. A part of it that is open is closed first; the part that is left then opens as the take.
        /// </summary>
        public async Task<bool> RemoveAsync(string path, string id)
        {
            var open = _session.Take;
            bool sameFile = open?.FilePath != null &&
                            string.Equals(open.FilePath, path, StringComparison.OrdinalIgnoreCase);
            if (sameFile && open.Whole == null)
            {
                RemoveFromOpen(open, id);
                return true;
            }

            if (sameFile)
            {
                await _session.SaveIfDirtyAsync();
                _session.Close();
            }

            try
            {
                bool collapsed = await Task.Run(() =>
                {
                    var rec = RecordingIO.Load(path);
                    rec.Parts = rec.Parts.Where(p => p.Id != id).ToList();
                    bool one = Collapse(rec);
                    RecordingIO.Save(rec, path);
                    return one;
                });
                _library.Refresh();
                if (sameFile) await _session.OpenAsync(path, true, collapsed ? null : open.PartId == id ? null : open.PartId);
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Error("Remove part: " + ex);
                _status.Show(new Toast
                {
                    Text = $"Could not change {Path.GetFileName(path)}: {ex.Message}. It may be open in another program.",
                    Kind = StatusKind.Error, Duration = TimeSpan.FromSeconds(8)
                });
                return false;
            }
        }
    }
}
