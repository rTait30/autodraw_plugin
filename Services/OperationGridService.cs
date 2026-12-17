using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using autodraw_plugin.Models.Operations;

namespace autodraw_plugin.Services;

/// <summary>
/// The states along the way, drawn beside one another - all positioning is
/// done here; the server places nothing.
///
/// - A loaded job, Layout Stack: the drawing after each operation, one after
///   another along the Direction, the job's drawing now last. Each is laid in
///   once and then left where it is: a run, ADBACK or ADFORWARD only adds what
///   is not there yet, after the last (Append).
/// - A loaded job, Layout Grid: what each operation drew, a cell per item.
/// - A free run, Stack: the states along the run between what was sent and
///   the result (LayBeside).
///
/// Every state is laid in exactly as the server sent it, its AUTODRAW stamp
/// and all, so any of them - or a copy - can be selected and sent again. What
/// is added is the placement mark (`AUTODRAW_PLACED`): the state it shows, the
/// lay-in it came in with, and how far it was moved from where the server
/// made it. The mark never keeps anything out of a send; an export takes it
/// off, and on a loaded job moves the entity back by it first, so the server
/// sees the drawing where it made it.
/// </summary>
public static class OperationGridService
{
    /// <summary>The XDATA application of the placement mark.</summary>
    public const string PlacedApp = "AUTODRAW_PLACED";

    // Every caption is this high, whatever the drawing's size: scaled to it, a
    // job spread over 50 m by its seams had 1500 mm captions. The gaps between
    // states still grow with the drawing.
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

    /// <summary>
    /// An entity's placement mark: the state it shows (0 for none kept), the
    /// lay-in it came with, and how far it has been moved from where the
    /// server made it. Null for one not laid in as a state.
    /// </summary>
    public static (int artifact, int lay, Vector3d at)? PlacedOf(Entity ent)
    {
        using ResultBuffer? mark = ent.GetXDataForApplication(PlacedApp);
        if (mark == null) return null;
        TypedValue[] values = mark.AsArray();
        if (values.Length < 5 || values[1].Value is not int artifact || values[2].Value is not int lay
            || values[3].Value is not double x || values[4].Value is not double y)
            return null;
        return (artifact, lay, new Vector3d(x, y, 0));
    }

    /// <summary>A state laid in: its entities, where they are, and how far they were moved.</summary>
    private sealed class Picture
    {
        public List<ObjectId> Ids { get; init; } = new();
        public Extents3d Box { get; set; }
        public int Artifact { get; init; }
        public int Lay { get; init; }
        public Vector3d At { get; set; }
    }

    /// <summary>
    /// A loaded job stacked: each operation's drawing not laid in yet, in
    /// order, after the last state laid in - the first ever with its top-left
    /// at the origin - and the job's drawing now (`current`, from `livePath`
    /// or `liveDrawing`) after them, unless it is the last laid in already.
    /// Nothing laid in before is moved or erased. Only operations after the
    /// newest already laid in are added, so a state ADOPTIONS History left out
    /// stays out; with nothing laid in, only the newest History operations.
    /// The caller holds the document lock.
    /// </summary>
    public static void Append(Database db, List<OperationStateDTO>? states, int? current,
                              string? livePath, string? liveDrawing, string? liveOperation, string direction)
    {
        bool down = string.Equals(direction, "Down", StringComparison.OrdinalIgnoreCase);
        List<(string label, OperationStateDTO state)> operations = Operations(states)
            .Select(op => (op.label, op.rows[^1])).ToList();

        // What is laid in already: each state's artifact, and the newest lay-in.
        var placed = new HashSet<int>();
        int lastLay = 0, lastArtifact = 0;
        Extents3d? last = null;
        using (Transaction tr = db.TransactionManager.StartTransaction())
        {
            var boxes = new Dictionary<int, Extents3d?>();
            foreach (ObjectId id in Modelspace(tr, db, OpenMode.ForRead))
            {
                if (tr.GetObject(id, OpenMode.ForRead) is not Entity ent || PlacedOf(ent) is not { } mark) continue;
                placed.Add(mark.artifact);
                boxes[mark.lay] = Grow(boxes.TryGetValue(mark.lay, out var had) ? had : null, Bounds(ent));
                if (mark.lay > lastLay) (lastLay, lastArtifact) = (mark.lay, mark.artifact);
            }
            if (lastLay > 0) last = boxes[lastLay];
            tr.Commit();
        }

        int newest = operations.FindLastIndex(op => placed.Contains(op.state.ArtifactId));
        var adding = operations.Skip(newest + 1).Where(op => op.state.ArtifactId != current).ToList();
        int depth = PluginSettings.Current.HistoryDepth;
        if (newest < 0 && depth > 0 && adding.Count > depth) adding = adding.Skip(adding.Count - depth).ToList();

        int lay = lastLay;
        var pictures = new List<(Picture picture, string label)>();
        TempTiming.Mute();
        foreach (var (label, state) in adding)
        {
            Picture? picture = Import(db, state.Path, state.Drawing, state.ArtifactId, ++lay);
            if (picture != null) pictures.Add((picture, label));
        }
        // The job's drawing now goes last, unless it is the last there already.
        if (current.HasValue && (lastArtifact != current.Value || pictures.Count > 0))
        {
            string now = operations.LastOrDefault(op => op.state.ArtifactId == current).label
                         ?? Label(liveOperation ?? "drawing");
            Picture? picture = Import(db, livePath, liveDrawing, current.Value, ++lay);
            if (picture != null) pictures.Add((picture, now));
        }
        TempTiming.Unmute();
        TempTiming.Lap($"lay in {pictures.Count} new states");

        using (Transaction tr = db.TransactionManager.StartTransaction())
        {
            AutoDrawVisualizer.EnsureLayer(tr, db, AutoDrawVisualizer.CaptionLayer);
            BlockTableRecord ms = Modelspace(tr, db, OpenMode.ForWrite);
            foreach (var (picture, label) in pictures)
            {
                Move(tr, picture, After(last, picture.Box, down));
                Caption(tr, ms, new Point3d(picture.Box.MinPoint.X, picture.Box.MaxPoint.Y + CaptionMm, 0),
                        label, CaptionMm);
                last = picture.Box;
            }
            tr.Commit();
        }
    }

    /// <summary>
    /// What each operation drew, a cell per item: operations along the
    /// Direction, the job's items across them, the job-wide rows first; beside
    /// the job's drawing, which is laid in where it was made.
    /// </summary>
    public static void LayGrid(Database db, List<OperationStateDTO>? states, string direction)
    {
        var operations = Operations(states);
        if (operations.Count == 0) return;
        bool down = string.Equals(direction, "Down", StringComparison.OrdinalIgnoreCase);
        var rows = operations.SelectMany(op => op.rows).ToList();
        List<int?> items = rows.Where(row => row.ItemId != null)
            .Select(row => row.ItemId).Distinct().OrderBy(id => id).ToList();
        if (rows.Any(row => row.ItemId == null)) items.Insert(0, null);

        Extents3d? live = Live(db);
        int lay = 0;
        var cells = new List<(int op, int lane, Picture picture)>();
        for (int op = 0; op < operations.Count; op++)
            foreach (OperationStateDTO row in operations[op].rows)
            {
                Picture? picture = Import(db, row.Path, row.Drawing, row.ArtifactId, ++lay);
                if (picture != null) cells.Add((op, items.IndexOf(row.ItemId), picture));
            }
        if (cells.Count == 0) return;

        double width = cells.Max(c => c.picture.Box.MaxPoint.X - c.picture.Box.MinPoint.X);
        double height = cells.Max(c => c.picture.Box.MaxPoint.Y - c.picture.Box.MinPoint.Y);
        double gap = Math.Max(Math.Max(width, height) * 0.15, 1.0);
        double cellW = width + gap, cellH = height + gap;
        const double text = CaptionMm;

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
    public static void LayBeside(Database db, ObjectId[] sent, List<OperationStateDTO>? states,
                                 List<ObjectId> result, string direction, string? caption = null)
    {
        bool down = string.Equals(direction, "Down", StringComparison.OrdinalIgnoreCase);

        int lay = NextLay(db);
        var pictures = new List<(Picture picture, string? caption)>();
        foreach (OperationStateDTO state in states ?? new List<OperationStateDTO>())
        {
            Picture? picture = Import(db, null, state.Drawing, 0, lay++);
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

    /// <summary>Erase every state laid in, and the captions over them.</summary>
    public static void Clear(Transaction tr, Database db)
    {
        foreach (ObjectId id in Modelspace(tr, db, OpenMode.ForRead))
        {
            if (tr.GetObject(id, OpenMode.ForRead) is Entity ent
                && (PlacedOf(ent) != null
                    || string.Equals(ent.Layer, AutoDrawVisualizer.CaptionLayer, StringComparison.OrdinalIgnoreCase)))
            {
                ent.UpgradeOpen();
                ent.Erase();
            }
        }
    }

    /// <summary>Each operation, as its rows by item - all but the last partial - and its label.</summary>
    private static List<(string label, List<OperationStateDTO> rows)> Operations(List<OperationStateDTO>? states)
    {
        // Only operations: a change made in CAD is kept in the history and the
        // log, but is no operation to show - the next one shows what came of it.
        var operations = new List<(string label, List<OperationStateDTO> rows)>();
        var waiting = new List<OperationStateDTO>();
        foreach (OperationStateDTO state in states ?? new List<OperationStateDTO>())
        {
            if (state.Source != "operation" || state.Operation == null) continue;
            waiting.Add(state);
            if (state.Partial) continue;
            operations.Add((Label(state.Operation), waiting));
            waiting = new List<OperationStateDTO>();
        }
        if (waiting.Count > 0) operations.Add((Label(waiting[^1].Operation), waiting));
        return operations;
    }

    /// <summary>
    /// A state's DXF laid in where it was made - from its kept file where
    /// there is one, else as sent - its stamps as they came, and the placement
    /// mark put on. Null when it holds nothing.
    /// </summary>
    private static Picture? Import(Database db, string? path, string? base64, int artifact, int lay)
    {
        if (string.IsNullOrEmpty(path) && string.IsNullOrEmpty(base64)) return null;
        List<ObjectId> laid = !string.IsNullOrEmpty(path)
            ? DxfTransferService.ImportFileIds(db, path)
            : DxfTransferService.ImportBase64Ids(db, base64!);

        using (Transaction tr = db.TransactionManager.StartTransaction())
        {
            EnsureApp(tr, db);
            var ids = new List<ObjectId>();
            Extents3d? box = null;
            foreach (ObjectId id in laid)
            {
                if (tr.GetObject(id, OpenMode.ForWrite) is not Entity ent) continue;
                Mark(ent, artifact, lay, new Vector3d());
                ids.Add(id);
                box = Grow(box, Bounds(ent));
            }
            tr.Commit();
            if (ids.Count == 0) return null;
            return new Picture { Ids = ids, Box = box ?? new Extents3d(), Artifact = artifact, Lay = lay };
        }
    }

    /// <summary>
    /// The placement mark put on, beside the entity's other XDATA: setting one
    /// application's data leaves every other application's as it was.
    /// </summary>
    private static void Mark(Entity ent, int artifact, int lay, Vector3d at) =>
        ent.XData = new ResultBuffer(
            new TypedValue((int)DxfCode.ExtendedDataRegAppName, PlacedApp),
            new TypedValue((int)DxfCode.ExtendedDataInteger32, artifact),
            new TypedValue((int)DxfCode.ExtendedDataInteger32, lay),
            new TypedValue((int)DxfCode.ExtendedDataReal, at.X),
            new TypedValue((int)DxfCode.ExtendedDataReal, at.Y));

    /// <summary>One more than the newest lay-in in the drawing.</summary>
    private static int NextLay(Database db)
    {
        int newest = 0;
        using (Transaction tr = db.TransactionManager.StartTransaction())
        {
            foreach (ObjectId id in Modelspace(tr, db, OpenMode.ForRead))
                if (tr.GetObject(id, OpenMode.ForRead) is Entity ent && PlacedOf(ent) is { } mark && mark.lay > newest)
                    newest = mark.lay;
            tr.Commit();
        }
        return newest + 1;
    }

    /// <summary>
    /// Where a state goes after the last laid in: the first ever with its
    /// top-left at the origin; after that to the right of the last, tops level,
    /// or under it running Down, left edges level - by a gap of those two alone.
    /// </summary>
    private static Vector3d After(Extents3d? last, Extents3d box, bool down) => last is not Extents3d before
        ? new Vector3d(-box.MinPoint.X, -box.MaxPoint.Y, 0)
        : down ? new Vector3d(before.MinPoint.X - box.MinPoint.X,
                              before.MinPoint.Y - Gap(before, box) - CaptionMm * 2 - box.MaxPoint.Y, 0)
               : new Vector3d(before.MaxPoint.X + Gap(before, box) - box.MinPoint.X,
                              before.MaxPoint.Y - box.MaxPoint.Y, 0);

    private static Extents3d? Bounds(Entity entity)
    {
        try { return entity.Bounds; }
        catch (Autodesk.AutoCAD.Runtime.Exception) { return null; }
    }

    /// <summary>A state moved, its placement mark saying how far from where the server made it.</summary>
    private static void Move(Transaction tr, Picture picture, Vector3d move)
    {
        if (move.IsZeroLength()) return;
        Matrix3d shift = Matrix3d.Displacement(move);
        picture.At += move;
        foreach (ObjectId id in picture.Ids)
        {
            var ent = (Entity)tr.GetObject(id, OpenMode.ForWrite);
            ent.TransformBy(shift);
            Mark(ent, picture.Artifact, picture.Lay, picture.At);
        }
        picture.Box = new Extents3d(picture.Box.MinPoint + move, picture.Box.MaxPoint + move);
    }

    private static void EnsureApp(Transaction tr, Database db)
    {
        var apps = (RegAppTable)tr.GetObject(db.RegAppTableId, OpenMode.ForRead);
        if (apps.Has(PlacedApp)) return;
        apps.UpgradeOpen();
        var app = new RegAppTableRecord { Name = PlacedApp };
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

    /// <summary>The extent of the job's drawing in the grid: everything but the decoration and the states.</summary>
    private static Extents3d? Live(Database db)
    {
        var decoration = new HashSet<string>(AutoDrawVisualizer.DecorationLayers,
                                             StringComparer.OrdinalIgnoreCase);
        using (Transaction tr = db.TransactionManager.StartTransaction())
        {
            Extents3d? box = null;
            foreach (ObjectId id in Modelspace(tr, db, OpenMode.ForRead))
                if (tr.GetObject(id, OpenMode.ForRead) is Entity ent && !decoration.Contains(ent.Layer)
                    && PlacedOf(ent) == null)
                    box = Grow(box, Bounds(ent));
            tr.Commit();
            return box;
        }
    }

    private static Extents3d? Union(Transaction tr, IEnumerable<ObjectId> ids) => ids
        .Select(id => tr.GetObject(id, OpenMode.ForRead) is Entity ent ? Bounds(ent) : null)
        .Aggregate((Extents3d?)null, Grow);

    private static double Size(Extents3d box) =>
        Math.Max(box.MaxPoint.X - box.MinPoint.X, box.MaxPoint.Y - box.MinPoint.Y);

    /// <summary>The gap between two states side by side: grown with the larger of the two only.</summary>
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
