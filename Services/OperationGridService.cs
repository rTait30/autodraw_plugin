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
///   (Direction Right) or above it (Down) - each captioned with the operation.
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
    }

    /// <summary>
    /// Lay a loaded job's history out, replacing the pictures there were.
    /// Nothing without states. Returns how far the live drawing was moved to
    /// sit after them (zero in the grid, which leaves it where it was made).
    /// The caller holds the document lock.
    /// </summary>
    public static Vector3d Lay(Document doc, List<OperationStateDTO>? states, string direction,
                               bool byItem, int? current)
    {
        Database db = doc.Database;
        using (Transaction tr = db.TransactionManager.StartTransaction())
        {
            Clear(tr, db);
            tr.Commit();
        }

        // Only operations: a change made in CAD is kept in the history and the
        // log, but is no operation to show - the next one shows what came of it.
        states = states?.Where(state => state.Source == "operation" && state.Operation != null).ToList();
        if (states == null || states.Count == 0) return new Vector3d();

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
            LayGrid(db, operations, direction);
            return new Vector3d();
        }
        return LayStack(db, operations, direction, current);
    }

    /// <summary>
    /// One picture per operation - the whole drawing after it - in order from
    /// the first, whose top-left is put at the origin, each after the one
    /// before (to the right, tops level, or down, left edges level), and the
    /// live drawing - the state after the newest, captioned as it - after the
    /// last. So a state stays where it was put as operations are added after
    /// it, and only the live drawing moves on. Returns how far it moved.
    /// </summary>
    private static Vector3d LayStack(Database db, List<(string label, List<OperationStateDTO> rows)> operations,
                                     string direction, int? current)
    {
        bool down = string.Equals(direction, "Down", StringComparison.OrdinalIgnoreCase);
        List<ObjectId> liveIds = LiveIds(db);
        Extents3d? live = Live(db);

        // The newest is the drawing in hand already: captioned, not drawn twice.
        string? now = null;
        var shown = operations.ToList();
        if (shown.Count > 0 && shown[^1].rows[^1].ArtifactId == current)
        {
            now = shown[^1].label;
            shown.RemoveAt(shown.Count - 1);
        }

        var pictures = new List<(Picture picture, string label)>();
        foreach (var (label, rows) in shown)
        {
            Picture? picture = Import(db, rows[^1].Drawing);
            if (picture != null) pictures.Add((picture, label));
        }

        if (pictures.Count == 0 && !live.HasValue) return new Vector3d();
        const double text = CaptionMm;

        // The first's top-left to the origin; each after the last placed, by a
        // gap of those two alone, so nothing placed moves for what comes after.
        Vector3d Place(Extents3d? last, Extents3d box) => last is not Extents3d before
            ? new Vector3d(-box.MinPoint.X, -box.MaxPoint.Y, 0)
            : down ? new Vector3d(before.MinPoint.X - box.MinPoint.X,
                                  before.MinPoint.Y - Gap(before, box) - text * 2 - box.MaxPoint.Y, 0)
                   : new Vector3d(before.MaxPoint.X + Gap(before, box) - box.MinPoint.X,
                                  before.MaxPoint.Y - box.MaxPoint.Y, 0);

        Vector3d shift = new Vector3d();
        using (Transaction tr = db.TransactionManager.StartTransaction())
        {
            AutoDrawVisualizer.EnsureLayer(tr, db, AutoDrawVisualizer.CaptionLayer);
            BlockTableRecord ms = Modelspace(tr, db, OpenMode.ForWrite);

            Extents3d? last = null;
            foreach (var (picture, label) in pictures)
            {
                Move(tr, picture, Place(last, picture.Box));
                Caption(tr, ms, new Point3d(picture.Box.MinPoint.X, picture.Box.MaxPoint.Y + text, 0), label, text);
                last = picture.Box;
            }
            if (live is Extents3d box)
            {
                shift = Place(last, box);
                if (!shift.IsZeroLength())
                {
                    Matrix3d move = Matrix3d.Displacement(shift);
                    foreach (ObjectId id in liveIds)
                        ((Entity)tr.GetObject(id, OpenMode.ForWrite)).TransformBy(move);
                }
                if (now != null)
                    Caption(tr, ms, new Point3d(box.MinPoint.X + shift.X, box.MaxPoint.Y + shift.Y + text, 0),
                            now, text);
            }
            tr.Commit();
        }
        return shift;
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
                Picture? picture = Import(db, row.Drawing);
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
            Picture? picture = Import(db, state.Drawing);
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
    /// A state's DXF laid in as a picture: cloned in where it was made, the
    /// AUTODRAW stamp swapped for the PICTURE one. Null when it holds nothing.
    /// </summary>
    private static Picture? Import(Database db, string? base64)
    {
        if (string.IsNullOrEmpty(base64)) return null;
        HashSet<ObjectId> before;
        using (Transaction tr = db.TransactionManager.StartTransaction())
        {
            before = new HashSet<ObjectId>(Modelspace(tr, db, OpenMode.ForRead).Cast<ObjectId>());
            tr.Commit();
        }
        DxfTransferService.ImportBase64(db, base64);

        using (Transaction tr = db.TransactionManager.StartTransaction())
        {
            EnsureApp(tr, db);
            var ids = new List<ObjectId>();
            Extents3d? box = null;
            foreach (ObjectId id in Modelspace(tr, db, OpenMode.ForRead))
            {
                if (before.Contains(id)) continue;
                var ent = (Entity)tr.GetObject(id, OpenMode.ForWrite);
                // Naming an application alone removes its data.
                if (ent.GetXDataForApplication("AUTODRAW") != null)
                    ent.XData = new ResultBuffer(new TypedValue((int)DxfCode.ExtendedDataRegAppName, "AUTODRAW"));
                ent.XData = new ResultBuffer(new TypedValue((int)DxfCode.ExtendedDataRegAppName, PictureApp),
                                             new TypedValue((int)DxfCode.ExtendedDataAsciiString, "picture"));
                ids.Add(id);
                box = Grow(box, ent.Bounds);
            }
            tr.Commit();
            if (ids.Count == 0 || !box.HasValue) return ids.Count == 0 ? null : new Picture { Ids = ids };
            return new Picture { Ids = ids, Box = box.Value };
        }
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
