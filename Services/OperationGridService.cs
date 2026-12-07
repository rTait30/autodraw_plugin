using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using autodraw_plugin.Models.Operations;

namespace autodraw_plugin.Services;

/// <summary>
/// Pictures of the states along the way, drawn beside the work in hand - all
/// positioning is done here; the server places nothing.
///
/// - A loaded job, Layout Stack: the drawing as it stood after each operation,
///   one per operation, in order, leading up to the live drawing - to its left
///   (Direction Right) or above it (Down) - each captioned with the operation,
///   and each item in a lane of its own through all of them.
/// - A loaded job, Layout Grid: what each operation drew, a cell per item.
/// - A free run, Stack: the states along the run between what was sent and
///   the result (LayBeside).
///
/// A picture is plain geometry on the layers it was drawn on - no block
/// reference to explode - with the AUTODRAW stamp taken off (it is a
/// picture, not the server's work) and the PICTURE stamp put on instead. That
/// stamp is what keeps it out of everything sent back (`IsPicture`), and what
/// lets the next lay-out clear it, so turning a layer off turns it off in the
/// pictures too.
/// </summary>
public static class OperationGridService
{
    /// <summary>The XDATA application a picture's entities carry, and nothing else does.</summary>
    public const string PictureApp = "AUTODRAW_PICTURE";

    // Pictures made as blocks before this, still to be recognised and cleared.
    private const string OldBlockPrefix = GridService.SnapshotPrefix + "OP";

    // Every caption is this high, whatever the drawing's size: scaled to it, a
    // job spread over 50 m by its seams had 1500 mm captions. The gaps between
    // pictures still grow with the drawing.
    private const double CaptionMm = 300.0;

    /// <summary>Whether a loaded job's history is drawn beside it, and so asked for.</summary>
    public static bool Shown => PluginSettings.Current.OperationsGrid
                                || string.Equals(PluginSettings.Current.Layout, "Stack",
                                                 StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// What a loaded job asks for its states as: in the grid, what each row
    /// drew; stacked, the whole drawing after it.
    /// </summary>
    public static string StatesAsked => PluginSettings.Current.OperationsGrid ? "1" : "full";

    /// <summary>Whether an entity is one of these pictures, never to be sent to the server.</summary>
    public static bool IsPicture(Entity entity)
    {
        if (entity is BlockReference placed
            && placed.Name.StartsWith(OldBlockPrefix, StringComparison.OrdinalIgnoreCase)) return true;
        using ResultBuffer? mark = entity.GetXDataForApplication(PictureApp);
        return mark != null;
    }

    /// <summary>A picture laid in: its entities, and where they are now.</summary>
    private sealed class Picture
    {
        public List<ObjectId> Ids { get; init; } = new();
        public Extents3d Box { get; set; }

        // Each entity's item lane, read off its stamp before the stamp went
        // (then settled by Assign).
        public Dictionary<ObjectId, int> Lanes { get; init; } = new();

        // Its items nested together on the fabric: laid whole, never in lanes.
        public bool Nested { get; set; }

        // The state it shows (its artifact), 0 for one never kept between lay-ins.
        public int Artifact { get; init; }

        // Laid in before and kept, rather than laid in now.
        public bool Kept { get; init; }

        // How far each entity has been moved from where the server made it.
        public Dictionary<ObjectId, Vector3d> At { get; init; } = new();
    }

    // The lane of everything that is no one item's: job-wide, or unstamped.
    private const int JobLane = int.MinValue;

    // Work stamped for several items at once (`items:=`) - the nest's fabric.
    private const int ManyLane = int.MaxValue;

    // Between one item's lane and the next, in Stack.
    private const double ItemGapMm = 1000.0;

    /// <summary>
    /// Where a loaded job's live drawing was moved to, item by item, in Stack:
    /// each lane's band across the Direction (x running Down, y running Right)
    /// as it is on screen, and how far that lane was moved. Every export takes
    /// an entity back by its own lane's move, so the server only ever sees the
    /// drawing where it made it.
    /// </summary>
    public sealed class Placement
    {
        public bool Down { get; init; }
        public Dictionary<int, (double lo, double hi, Vector3d shift)> Lanes { get; init; } = new();

        public static Placement None => new();

        public bool IsZero => Lanes.Values.All(lane => lane.shift.IsZeroLength());

        /// <summary>
        /// How far an entity was moved: by the lane it lies in on screen, the
        /// nearest where it lies in none. Only where it is, never its stamp -
        /// what a person moves or copies is where they put it, whatever item
        /// the line it came from was.
        /// </summary>
        public Vector3d Of(Entity entity)
        {
            if (Lanes.Count == 0) return new Vector3d();
            Extents3d? box = Bounds(entity);
            if (!box.HasValue) return Lanes.TryGetValue(JobLane, out var job) ? job.shift : new Vector3d();
            double at = Down ? (box.Value.MinPoint.X + box.Value.MaxPoint.X) / 2
                             : (box.Value.MinPoint.Y + box.Value.MaxPoint.Y) / 2;
            return Lanes.Values.OrderBy(l => at < l.lo ? l.lo - at : at > l.hi ? at - l.hi : 0.0)
                        .First().shift;
        }
    }

    /// <summary>
    /// Lay a loaded job's history out. In the grid every picture is laid
    /// afresh; stacked, a picture still wanted is kept where it is and moved
    /// only if its place has changed (LayStack). Returns how far the live
    /// drawing was moved to sit after them (none in the grid, which leaves it
    /// where it was made). The caller holds the document lock.
    /// </summary>
    public static Placement Lay(Document doc, List<OperationStateDTO>? states, string direction,
                                bool byItem, int? current)
    {
        Database db = doc.Database;

        // Only operations: a change made in CAD is kept in the history and the
        // log, but is no operation to show - the next one shows what came of it.
        states = states?.Where(state => state.Source == "operation" && state.Operation != null).ToList()
                 ?? new List<OperationStateDTO>();

        // An operation is its rows by item, all but the last partial.
        var operations = new List<(string label, List<OperationStateDTO> rows)>();
        var waiting = new List<OperationStateDTO>();
        foreach (OperationStateDTO state in states)
        {
            waiting.Add(state);
            if (state.Partial) continue;
            operations.Add((Label(state.Operation), waiting));
            waiting = new List<OperationStateDTO>();
        }
        if (waiting.Count > 0) operations.Add((Label(waiting[^1].Operation), waiting));

        if (byItem)
        {
            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                Clear(tr, db);
                tr.Commit();
            }
            if (operations.Count > 0) LayGrid(db, operations, direction);
            return Placement.None;
        }
        return LayStack(db, operations, direction, current);
    }

    /// <summary>
    /// One picture per operation - the whole drawing after it - in order from
    /// the first, whose top-left is put at the origin, each after the one
    /// before (to the right, tops level, or down, left edges level), and the
    /// live drawing - the state after the newest, captioned as it - after the
    /// last. Only the newest ADOPTIONS History operations, where it is set.
    ///
    /// Within every state each item has a lane of its own, across the
    /// Direction - side by side running Down, one under another running
    /// Right - the job-wide work first. A lane is as wide as its item is at
    /// its widest in any state, the live drawing included, and a gap clear of
    /// the next, so items never overlap and an item stays in one line through
    /// the whole history. All of it is placed again on every lay-in, so an
    /// item grown by a later operation moves the earlier states too.
    ///
    /// A picture laid in before is kept, not laid in again: each of its
    /// entities carries the state it shows, its lane and how far it has been
    /// moved from where the server made it (Tag), so its place is worked out
    /// from there and it is moved only by the difference - on ADBACK and
    /// ADFORWARD usually not at all. Pictures no longer wanted are erased.
    /// Returns where the live drawing's lanes went.
    /// </summary>
    private static Placement LayStack(Database db, List<(string label, List<OperationStateDTO> rows)> operations,
                                      string direction, int? current)
    {
        bool down = string.Equals(direction, "Down", StringComparison.OrdinalIgnoreCase);

        // The newest is the drawing in hand already: captioned, not drawn twice.
        string? now = null;
        var shown = operations.ToList();
        if (shown.Count > 0 && shown[^1].rows[^1].ArtifactId == current)
        {
            now = shown[^1].label;
            shown.RemoveAt(shown.Count - 1);
        }
        int depth = PluginSettings.Current.HistoryDepth;
        if (depth > 0 && shown.Count > depth) shown = shown.Skip(shown.Count - depth).ToList();
        var wanted = new HashSet<int>(shown.Select(op => op.rows[^1].ArtifactId));

        // The pictures there already: each still wanted kept as it was laid,
        // the rest - and any from before pictures were tagged - erased.
        var kept = new Dictionary<int, Picture>();
        int erased = 0;
        using (Transaction tr = db.TransactionManager.StartTransaction())
        {
            foreach (ObjectId id in Modelspace(tr, db, OpenMode.ForRead))
            {
                if (tr.GetObject(id, OpenMode.ForRead) is not Entity ent || !IsPicture(ent)) continue;
                var tag = ent is BlockReference ? null : TagOf(ent);
                if (tag is { } held && held.artifact != 0 && wanted.Contains(held.artifact))
                {
                    if (!kept.TryGetValue(held.artifact, out Picture? picture))
                        kept[held.artifact] = picture = new Picture { Artifact = held.artifact, Kept = true };
                    picture.Ids.Add(id);
                    picture.Lanes[id] = held.lane;
                    picture.At[id] = held.at;
                }
                else
                {
                    ent.UpgradeOpen();
                    ent.Erase();
                    erased++;
                }
            }
            tr.Commit();
        }
        TempTiming.Lap($"pictures: {kept.Count} kept, {erased} erased");
        if (operations.Count == 0) return Placement.None;

        List<ObjectId> liveIds = LiveIds(db);
        var liveLanes = new Dictionary<ObjectId, int>();
        using (Transaction tr = db.TransactionManager.StartTransaction())
        {
            foreach (ObjectId id in liveIds)
                liveLanes[id] = LaneOf((Entity)tr.GetObject(id, OpenMode.ForRead));
            tr.Commit();
        }

        var pictures = new List<(Picture picture, string label)>();
        int imported = 0;
        TempTiming.Mute();
        foreach (var (label, rows) in shown)
        {
            OperationStateDTO state = rows[^1];
            Picture? picture = kept.TryGetValue(state.ArtifactId, out Picture? held)
                ? held
                : Import(db, state.Path, state.Drawing, state.ArtifactId);
            if (picture == null) continue;
            if (!picture.Kept) imported++;
            pictures.Add((picture, label));
        }
        TempTiming.Unmute();
        TempTiming.Lap($"lay in {imported} new pictures");

        var live = new Picture { Ids = liveIds, Lanes = liveLanes };
        if (pictures.Count == 0 && liveIds.Count == 0) return Placement.None;
        const double text = CaptionMm;

        // The first's top-left to the origin; each after the last placed, by a
        // gap of those two alone.
        Vector3d Place(Extents3d? last, Extents3d box) => last is not Extents3d before
            ? new Vector3d(-box.MinPoint.X, -box.MaxPoint.Y, 0)
            : down ? new Vector3d(before.MinPoint.X - box.MinPoint.X,
                                  before.MinPoint.Y - Gap(before, box) - text * 2 - box.MaxPoint.Y, 0)
                   : new Vector3d(before.MaxPoint.X + Gap(before, box) - box.MinPoint.X,
                                  before.MaxPoint.Y - box.MaxPoint.Y, 0);

        var placement = new Placement { Down = down };
        int moved = 0;
        using (Transaction tr = db.TransactionManager.StartTransaction())
        {
            AutoDrawVisualizer.EnsureLayer(tr, db, AutoDrawVisualizer.CaptionLayer);
            BlockTableRecord ms = Modelspace(tr, db, OpenMode.ForWrite);

            // Each entity's box where the server made it: where it is now, less
            // how far it has been moved.
            var origin = new Dictionary<ObjectId, Extents3d?>();
            Extents3d? Origin(Picture picture, ObjectId id)
            {
                if (origin.TryGetValue(id, out Extents3d? known)) return known;
                Extents3d? box = Bounds((Entity)tr.GetObject(id, OpenMode.ForRead));
                if (box.HasValue && picture.At.TryGetValue(id, out Vector3d at) && !at.IsZeroLength())
                    box = new Extents3d(box.Value.MinPoint - at, box.Value.MaxPoint - at);
                origin[id] = box;
                return box;
            }

            // Each state's entities settled into lanes: a nested state is laid
            // whole; otherwise what carries no item of its own goes with the
            // item it lies inside - a panel number with its panel - and
            // anything else with the job. A kept picture's are settled already.
            void Assign(Picture picture)
            {
                picture.Nested = picture.Lanes.Values.Contains(ManyLane);
                if (picture.Nested || picture.Kept) return;
                var items = new Dictionary<int, Extents3d>();
                foreach (var (id, lane) in picture.Lanes)
                {
                    if (lane == JobLane) continue;
                    Extents3d? wider = Grow(items.TryGetValue(lane, out var had) ? had : null, Origin(picture, id));
                    if (wider.HasValue) items[lane] = wider.Value;
                }
                foreach (ObjectId id in picture.Ids)
                {
                    if (picture.Lanes.TryGetValue(id, out int lane) && lane != JobLane) continue;
                    picture.Lanes[id] = JobLane;
                    if (Origin(picture, id) is not Extents3d own) continue;
                    double x = (own.MinPoint.X + own.MaxPoint.X) / 2, y = (own.MinPoint.Y + own.MaxPoint.Y) / 2;
                    foreach (var (item, cell) in items.OrderBy(pair => Area(pair.Value)))
                        if (x >= cell.MinPoint.X && x <= cell.MaxPoint.X && y >= cell.MinPoint.Y && y <= cell.MaxPoint.Y)
                        {
                            picture.Lanes[id] = item;
                            break;
                        }
                }
            }
            foreach (Picture picture in pictures.Select(p => p.picture).Append(live)) Assign(picture);

            // Each lane's extent over every state laid in lanes, where the
            // server made it.
            var extent = new Dictionary<int, Extents3d>();
            foreach (Picture picture in pictures.Select(p => p.picture).Append(live).Where(p => !p.Nested))
                foreach (ObjectId id in picture.Ids)
                {
                    int lane = picture.Lanes.TryGetValue(id, out int l) ? l : JobLane;
                    Extents3d? wider = Grow(extent.TryGetValue(lane, out var had) ? had : null, Origin(picture, id));
                    if (wider.HasValue) extent[lane] = wider.Value;
                }

            // The lanes one after another across the Direction, each squared
            // to the same edge along it: tops level running Down, left edges
            // level running Right.
            var laneShift = new Dictionary<int, Vector3d>();
            double cursor = 0.0;
            foreach (var (lane, span) in extent.OrderBy(pair => pair.Key))
            {
                if (down)
                {
                    laneShift[lane] = new Vector3d(cursor - span.MinPoint.X, -span.MaxPoint.Y, 0);
                    cursor += span.MaxPoint.X - span.MinPoint.X + ItemGapMm;
                }
                else
                {
                    laneShift[lane] = new Vector3d(-span.MinPoint.X, cursor - span.MaxPoint.Y, 0);
                    cursor -= span.MaxPoint.Y - span.MinPoint.Y + ItemGapMm;
                }
            }

            Vector3d LaneMove(Picture picture, ObjectId id)
            {
                if (picture.Nested) return new Vector3d();
                int lane = picture.Lanes.TryGetValue(id, out int l) ? l : JobLane;
                return laneShift.TryGetValue(lane, out Vector3d by) ? by : new Vector3d();
            }

            // A state's box with its entities in their lanes, before it is placed.
            Extents3d? Spread(Picture picture)
            {
                Extents3d? drawn = null;
                foreach (ObjectId id in picture.Ids)
                    if (Origin(picture, id) is Extents3d own)
                    {
                        Vector3d by = LaneMove(picture, id);
                        drawn = Grow(drawn, new Extents3d(own.MinPoint + by, own.MaxPoint + by));
                    }
                return drawn;
            }

            Extents3d? last = null;
            foreach (var (picture, label) in pictures)
            {
                if (Spread(picture) is not Extents3d spread) continue;
                Vector3d place = Place(last, spread);
                // Each entity moved only by how far its place is from where it is.
                foreach (ObjectId id in picture.Ids)
                {
                    Vector3d target = LaneMove(picture, id) + place;
                    Vector3d had = picture.At.TryGetValue(id, out Vector3d at) ? at : new Vector3d();
                    if ((target - had).Length < 1e-9) continue;
                    var ent = (Entity)tr.GetObject(id, OpenMode.ForWrite);
                    ent.TransformBy(Matrix3d.Displacement(target - had));
                    Tag(ent, picture.Artifact, picture.Lanes.TryGetValue(id, out int lane) ? lane : JobLane, target);
                    moved++;
                }
                picture.Box = new Extents3d(spread.MinPoint + place, spread.MaxPoint + place);
                Caption(tr, ms, new Point3d(picture.Box.MinPoint.X, picture.Box.MaxPoint.Y + text, 0), label, text);
                last = picture.Box;
            }
            if (Spread(live) is Extents3d box)
            {
                Vector3d shift = Place(last, box);
                foreach (ObjectId id in live.Ids)
                {
                    Vector3d by = LaneMove(live, id) + shift;
                    if (!by.IsZeroLength())
                        ((Entity)tr.GetObject(id, OpenMode.ForWrite)).TransformBy(Matrix3d.Displacement(by));
                }
                live.Box = new Extents3d(box.MinPoint + shift, box.MaxPoint + shift);
                if (now != null)
                    Caption(tr, ms, new Point3d(live.Box.MinPoint.X, live.Box.MaxPoint.Y + text, 0), now, text);
                if (live.Nested)
                    placement.Lanes[JobLane] = (double.MinValue, double.MaxValue, shift);
                else
                    foreach (var (lane, at) in extent)
                    {
                        Vector3d movedBy = laneShift[lane] + shift;
                        placement.Lanes[lane] = down
                            ? (at.MinPoint.X + movedBy.X, at.MaxPoint.X + movedBy.X, movedBy)
                            : (at.MinPoint.Y + movedBy.Y, at.MaxPoint.Y + movedBy.Y, movedBy);
                    }
            }
            tr.Commit();
        }
        TempTiming.Lap($"lay out ({moved} picture entities moved)");
        return placement;
    }

    /// <summary>
    /// What each operation drew, a cell per item: operations along the
    /// Direction, the job's items across them, the job-wide rows first.
    /// </summary>
    private static void LayGrid(Database db, List<(string label, List<OperationStateDTO> rows)> operations,
                                string direction)
    {
        bool down = string.Equals(direction, "Down", StringComparison.OrdinalIgnoreCase);
        var rows = operations.SelectMany(op => op.rows).ToList();
        List<int?> items = rows.Where(row => row.ItemId != null)
            .Select(row => row.ItemId).Distinct().OrderBy(id => id).ToList();
        if (rows.Any(row => row.ItemId == null)) items.Insert(0, null);

        var cells = new List<(int op, int lane, Picture picture)>();
        for (int op = 0; op < operations.Count; op++)
            foreach (OperationStateDTO row in operations[op].rows)
            {
                Picture? picture = Import(db, row.Path, row.Drawing, 0);
                if (picture != null) cells.Add((op, items.IndexOf(row.ItemId), picture));
            }
        if (cells.Count == 0) return;

        double width = cells.Max(c => c.picture.Box.MaxPoint.X - c.picture.Box.MinPoint.X);
        double height = cells.Max(c => c.picture.Box.MaxPoint.Y - c.picture.Box.MinPoint.Y);
        double gap = Math.Max(Math.Max(width, height) * 0.15, 1.0);
        double cellW = width + gap, cellH = height + gap;
        const double text = CaptionMm;

        Extents3d? live = Live(db, cells.SelectMany(c => c.picture.Ids));
        double left = live.HasValue ? (down ? live.Value.MinPoint.X : live.Value.MaxPoint.X + gap) : 0.0;
        double top = live.HasValue ? (down ? live.Value.MinPoint.Y - gap : live.Value.MaxPoint.Y) : 0.0;
        double x0 = left + text * 14, y0 = top - text * 3;
        Point2d CellAt(int operation, int lane) => down
            ? new Point2d(x0 + lane * cellW, y0 - (operation + 1) * cellH)
            : new Point2d(x0 + operation * cellW, y0 - (lane + 1) * cellH);

        using (Transaction tr = db.TransactionManager.StartTransaction())
        {
            AutoDrawVisualizer.EnsureLayer(tr, db, AutoDrawVisualizer.CaptionLayer);
            BlockTableRecord ms = Modelspace(tr, db, OpenMode.ForWrite);
            foreach (var (op, lane, picture) in cells)
            {
                Point2d cell = CellAt(op, lane);
                Move(tr, picture, new Vector3d(cell.X + gap / 2 - picture.Box.MinPoint.X,
                                               cell.Y + gap / 2 - picture.Box.MinPoint.Y, 0));
            }
            for (int op = 0; op < operations.Count; op++)
            {
                Point2d at = CellAt(op, 0);
                Caption(tr, ms, down ? new Point3d(left, at.Y + cellH / 2, 0)
                                     : new Point3d(at.X, top - text * 1.5, 0), operations[op].label, text);
            }
            for (int lane = 0; lane < items.Count; lane++)
            {
                Point2d at = CellAt(0, lane);
                Caption(tr, ms, down ? new Point3d(at.X, top - text * 1.5, 0)
                                     : new Point3d(left, at.Y + cellH / 2, 0),
                        items[lane] == null ? "Job" : $"Item {items[lane]}", text);
            }
            tr.Commit();
        }
    }

    /// <summary>
    /// A free run stacked: what came back laid beside what was sent - to its
    /// right, or under it - and before it, in order, the drawing after each
    /// step along the way (`states`), each captioned with its step, and the
    /// result with `caption`, the step it is the state after. The caller holds
    /// the document lock.
    /// </summary>
    public static void LayBeside(Document doc, ObjectId[] sent, List<OperationStateDTO>? states,
                                 List<ObjectId> result, string direction, string? caption = null)
    {
        Database db = doc.Database;
        bool down = string.Equals(direction, "Down", StringComparison.OrdinalIgnoreCase);

        var pictures = new List<(Picture picture, string? caption)>();
        foreach (OperationStateDTO state in states ?? new List<OperationStateDTO>())
        {
            Picture? picture = Import(db, null, state.Drawing, 0);
            if (picture != null) pictures.Add((picture, state.Caption));
        }

        using (Transaction tr = db.TransactionManager.StartTransaction())
        {
            AutoDrawVisualizer.EnsureLayer(tr, db, AutoDrawVisualizer.CaptionLayer);
            BlockTableRecord ms = Modelspace(tr, db, OpenMode.ForWrite);

            Extents3d? last = Union(tr, sent);
            Extents3d? mine = Union(tr, result);
            const double text = CaptionMm;

            // Clear of the last thing placed, one way only, by a gap of those
            // two alone - so a large later state never spreads out earlier ones.
            Vector3d Beside(Extents3d box) => last is not Extents3d after
                ? new Vector3d(0, 0, 0)
                : down ? new Vector3d(0, after.MinPoint.Y - Gap(after, box) - text * 2 - box.MaxPoint.Y, 0)
                       : new Vector3d(after.MaxPoint.X + Gap(after, box) - box.MinPoint.X, 0, 0);

            foreach (var (picture, said) in pictures)
            {
                Move(tr, picture, Beside(picture.Box));
                if (!string.IsNullOrEmpty(said))
                    Caption(tr, ms, new Point3d(picture.Box.MinPoint.X, picture.Box.MaxPoint.Y + text, 0),
                            Label(said), text);
                last = picture.Box;
            }

            if (mine.HasValue)
            {
                Vector3d move = Beside(mine.Value);
                Matrix3d shift = Matrix3d.Displacement(move);
                foreach (ObjectId id in result)
                    ((Entity)tr.GetObject(id, OpenMode.ForWrite)).TransformBy(shift);
                if (!string.IsNullOrEmpty(caption))
                    Caption(tr, ms, new Point3d(mine.Value.MinPoint.X + move.X, mine.Value.MaxPoint.Y + move.Y + text, 0),
                            Label(caption), text);
            }
            tr.Commit();
        }
    }

    /// <summary>Erase every picture: the entities marked as one, and any made as blocks before.</summary>
    public static void Clear(Transaction tr, Database db)
    {
        foreach (ObjectId id in Modelspace(tr, db, OpenMode.ForRead))
        {
            if (tr.GetObject(id, OpenMode.ForRead) is Entity ent && IsPicture(ent))
            {
                ent.UpgradeOpen();
                ent.Erase();
            }
        }
    }

    /// <summary>
    /// A state's DXF laid in as a picture - from its kept file where there is
    /// one, else as sent - cloned in where it was made, the AUTODRAW stamp
    /// swapped for the PICTURE one (Tag: the state, its lane, not moved yet).
    /// Null when it holds nothing.
    /// </summary>
    private static Picture? Import(Database db, string? path, string? base64, int artifact)
    {
        if (string.IsNullOrEmpty(path) && string.IsNullOrEmpty(base64)) return null;
        List<ObjectId> laid = !string.IsNullOrEmpty(path)
            ? DxfTransferService.ImportFileIds(db, path)
            : DxfTransferService.ImportBase64Ids(db, base64!);

        using (Transaction tr = db.TransactionManager.StartTransaction())
        {
            EnsureApp(tr, db);
            var ids = new List<ObjectId>();
            var lanes = new Dictionary<ObjectId, int>();
            Extents3d? box = null;
            foreach (ObjectId id in laid)
            {
                if (tr.GetObject(id, OpenMode.ForWrite) is not Entity ent) continue;
                int lane = LaneOf(ent);
                lanes[id] = lane;
                // Naming an application alone removes its data.
                if (ent.GetXDataForApplication("AUTODRAW") != null)
                    ent.XData = new ResultBuffer(new TypedValue((int)DxfCode.ExtendedDataRegAppName, "AUTODRAW"));
                Tag(ent, artifact, lane, new Vector3d());
                ids.Add(id);
                box = Grow(box, Bounds(ent));
            }
            tr.Commit();
            if (ids.Count == 0) return null;
            return box.HasValue
                ? new Picture { Ids = ids, Box = box.Value, Lanes = lanes, Artifact = artifact }
                : new Picture { Ids = ids, Lanes = lanes, Artifact = artifact };
        }
    }

    /// <summary>
    /// A picture's mark: the state it shows (0 for none kept), its lane, and
    /// how far it has been moved from where the server made it.
    /// </summary>
    private static void Tag(Entity ent, int artifact, int lane, Vector3d at) =>
        ent.XData = new ResultBuffer(
            new TypedValue((int)DxfCode.ExtendedDataRegAppName, PictureApp),
            new TypedValue((int)DxfCode.ExtendedDataAsciiString, "picture"),
            new TypedValue((int)DxfCode.ExtendedDataInteger32, artifact),
            new TypedValue((int)DxfCode.ExtendedDataInteger32, lane),
            new TypedValue((int)DxfCode.ExtendedDataReal, at.X),
            new TypedValue((int)DxfCode.ExtendedDataReal, at.Y));

    /// <summary>A picture's mark read back; a picture marked before it said more is state 0.</summary>
    private static (int artifact, int lane, Vector3d at)? TagOf(Entity ent)
    {
        using ResultBuffer? mark = ent.GetXDataForApplication(PictureApp);
        if (mark == null) return null;
        TypedValue[] values = mark.AsArray();
        if (values.Length < 6 || values[2].Value is not int artifact || values[3].Value is not int lane
            || values[4].Value is not double x || values[5].Value is not double y)
            return (0, JobLane, new Vector3d());
        return (artifact, lane, new Vector3d(x, y, 0));
    }

    /// <summary>
    /// The item an entity is drawn for, off its AUTODRAW stamp (`item:=3`);
    /// `ManyLane` for work stamped for several (`items:=[...]`, the nest's
    /// fabric); the job's lane for anything else.
    /// </summary>
    private static int LaneOf(Entity entity)
    {
        using ResultBuffer? stamp = entity.GetXDataForApplication("AUTODRAW");
        if (stamp == null) return JobLane;
        foreach (TypedValue value in stamp)
        {
            if (value.Value is not string pair) continue;
            if (pair.StartsWith("item:=", StringComparison.Ordinal) && int.TryParse(pair.Substring(6), out int item))
                return item;
            if (pair.StartsWith("items:=", StringComparison.Ordinal)) return ManyLane;
        }
        return JobLane;
    }

    private static double Area(Extents3d box) =>
        (box.MaxPoint.X - box.MinPoint.X) * (box.MaxPoint.Y - box.MinPoint.Y);

    private static Extents3d? Bounds(Entity entity)
    {
        try { return entity.Bounds; }
        catch (Autodesk.AutoCAD.Runtime.Exception) { return null; }
    }

    private static void Move(Transaction tr, Picture picture, Vector3d move)
    {
        if (move.IsZeroLength()) return;
        Matrix3d shift = Matrix3d.Displacement(move);
        foreach (ObjectId id in picture.Ids)
            ((Entity)tr.GetObject(id, OpenMode.ForWrite)).TransformBy(shift);
        picture.Box = new Extents3d(picture.Box.MinPoint + move, picture.Box.MaxPoint + move);
    }

    private static void EnsureApp(Transaction tr, Database db)
    {
        var apps = (RegAppTable)tr.GetObject(db.RegAppTableId, OpenMode.ForRead);
        if (apps.Has(PictureApp)) return;
        apps.UpgradeOpen();
        var app = new RegAppTableRecord { Name = PictureApp };
        apps.Add(app);
        tr.AddNewlyCreatedDBObject(app, true);
    }

    /// <summary>The operation's name and nothing else: no version, no recipe.</summary>
    private static string Label(string? operation) => (operation ?? "?").Split('@')[0];

    private static void Caption(Transaction tr, BlockTableRecord ms, Point3d at, string words, double height)
    {
        var caption = new DBText
        {
            Position = at,
            Height = height,
            TextString = words,
            Layer = AutoDrawVisualizer.CaptionLayer,
        };
        ms.AppendEntity(caption);
        tr.AddNewlyCreatedDBObject(caption, true);
    }

    private static BlockTableRecord Modelspace(Transaction tr, Database db, OpenMode mode)
    {
        BlockTable bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
        return (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], mode);
    }

    /// <summary>The drawing in hand: everything in modelspace but the decoration and the pictures.</summary>
    /// <summary>The drawing in hand's entities: everything in modelspace but the decoration and the pictures.</summary>
    private static List<ObjectId> LiveIds(Database db)
    {
        var decoration = new HashSet<string>(AutoDrawVisualizer.DecorationLayers,
                                             StringComparer.OrdinalIgnoreCase);
        using (Transaction tr = db.TransactionManager.StartTransaction())
        {
            var ids = new List<ObjectId>();
            foreach (ObjectId id in Modelspace(tr, db, OpenMode.ForRead))
                if (tr.GetObject(id, OpenMode.ForRead) is Entity ent && !decoration.Contains(ent.Layer) && !IsPicture(ent))
                    ids.Add(id);
            tr.Commit();
            return ids;
        }
    }

    private static Extents3d? Live(Database db, IEnumerable<ObjectId>? besides = null)
    {
        var decoration = new HashSet<string>(AutoDrawVisualizer.DecorationLayers,
                                             StringComparer.OrdinalIgnoreCase);
        var skip = new HashSet<ObjectId>(besides ?? Enumerable.Empty<ObjectId>());
        using (Transaction tr = db.TransactionManager.StartTransaction())
        {
            Extents3d? box = null;
            foreach (ObjectId id in Modelspace(tr, db, OpenMode.ForRead))
            {
                if (skip.Contains(id)) continue;
                if (tr.GetObject(id, OpenMode.ForRead) is Entity ent && !decoration.Contains(ent.Layer) && !IsPicture(ent))
                    box = Grow(box, ent.Bounds);
            }
            tr.Commit();
            return box;
        }
    }

    private static Extents3d? Union(Transaction tr, IEnumerable<ObjectId> ids) => ids
        .Select(id => (tr.GetObject(id, OpenMode.ForRead) as Entity)?.Bounds)
        .Aggregate((Extents3d?)null, Grow);

    private static double Size(Extents3d box) =>
        Math.Max(box.MaxPoint.X - box.MinPoint.X, box.MaxPoint.Y - box.MinPoint.Y);

    /// <summary>The gap between two pictures side by side: grown with the larger of the two only.</summary>
    private static double Gap(Extents3d one, Extents3d other) =>
        Math.Max(Math.Max(Size(one), Size(other)) * 0.15, 1.0);

    private static Extents3d? Grow(Extents3d? box, Extents3d? more)
    {
        if (!more.HasValue) return box;
        if (!box.HasValue) return more;
        Extents3d grown = box.Value;
        grown.AddExtents(more.Value);
        return grown;
    }
}
