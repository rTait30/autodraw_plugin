using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;

namespace autodraw_plugin.Services;

/// <summary>
/// Rebuilds the drawing's groups after a redraw, one per drawn piece.
///
/// A group refers to its members by their handles, which only survive a file
/// being opened. The redraw contract parses the server's DXF and clones the
/// entities into a document that is already open, so they arrive with new
/// handles and the groups the server sent refer to nothing.
///
/// Nothing is needed from the server to rebuild them. Every entity it owns
/// carries its own piece number in its AUTODRAW XDATA, so once the entities are
/// drawn, bucketing them by that number and making one group per bucket is the
/// whole job. It is the same loop whatever the drawing holds - `object` is the
/// automation's own idea rather than any product's, so this never has to know
/// what a panel or a doubler is.
///
/// The drawing must stay at R2000 or later. R12 has no objects section, so it
/// cannot carry a group at all, and anything that saves down to it drops them
/// with no error.
/// </summary>
public static class PieceGroupService
{
    public const string GroupPrefix = "PIECE_";

    /// <summary>The XDATA pair that says which piece an entity belongs to.</summary>
    private const string ObjectMarker = "object:=";

    /// <summary>
    /// Group each piece in modelspace not grouped already, and drop the
    /// PIECE_ groups nothing live is left in. Returns how many groups were
    /// made. Runs inside the caller's transaction, after the import.
    ///
    /// A piece already in a group keeps it: the states laid in beside one
    /// another stay as they were, and a copy made in CAD keeps the group
    /// AutoCAD gave it rather than being grouped with what it was copied from,
    /// whose stamps it shares.
    /// </summary>
    public static int Rebuild(Transaction tr, Database db)
    {
        var pieces = new Dictionary<string, ObjectIdCollection>(StringComparer.Ordinal);

        BlockTable bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
        BlockTableRecord ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);

        foreach (ObjectId id in ms)
        {
            Entity ent = tr.GetObject(id, OpenMode.ForRead) as Entity;
            if (ent == null || Grouped(tr, ent)) continue;

            string piece = PieceOf(ent);
            if (piece == null) continue;
            // Each state laid in beside the others has its own pieces, which
            // share their numbers with the same pieces in every other state.
            if (OperationGridService.PlacedOf(ent) is { } placed) piece = $"{placed.lay}_{piece}";

            if (!pieces.TryGetValue(piece, out ObjectIdCollection members))
            {
                members = new ObjectIdCollection();
                pieces[piece] = members;
            }
            members.Add(id);
        }

        DBDictionary groups = (DBDictionary)tr.GetObject(db.GroupDictionaryId, OpenMode.ForWrite);

        // A redraw's erased pieces leave their groups holding nothing; left
        // alone they would pile up one dead set per step.
        var stale = new List<ObjectId>();
        foreach (DBDictionaryEntry entry in groups)
        {
            if (!entry.Key.StartsWith(GroupPrefix, StringComparison.Ordinal)) continue;
            var held = (Group)tr.GetObject(entry.Value, OpenMode.ForRead);
            if (held.GetAllEntityIds().All(member => member.IsErased)) stale.Add(entry.Value);
        }
        foreach (ObjectId id in stale)
        {
            ((Group)tr.GetObject(id, OpenMode.ForWrite)).Erase();
        }

        foreach (KeyValuePair<string, ObjectIdCollection> piece in pieces)
        {
            string name = GroupPrefix + piece.Key;
            for (int again = 2; groups.Contains(name); again++) name = $"{GroupPrefix}{piece.Key}_{again}";

            // Selectable, which is the point of the exercise: picking one of a
            // piece's seventeen entities takes hold of all of them, so nothing
            // is left behind at the old position when it is dragged.
            Group group = new Group(name, true);
            groups.SetAt(name, group);
            tr.AddNewlyCreatedDBObject(group, true);
            group.Append(piece.Value);
        }

        return pieces.Count;
    }

    /// <summary>Whether an entity is in a group already - one of ours, or one AutoCAD made for a copy.</summary>
    private static bool Grouped(Transaction tr, Entity ent)
    {
        ObjectIdCollection reactors = ent.GetPersistentReactorIds();
        if (reactors == null) return false;
        foreach (ObjectId reactor in reactors)
            if (!reactor.IsErased && tr.GetObject(reactor, OpenMode.ForRead) is Group) return true;
        return false;
    }

    /// <summary>
    /// The highest piece number anywhere in modelspace, or 0 where there is none.
    ///
    /// Sent with a free operation so the pieces it hands back are numbered
    /// above every piece already here: a group is made per number across the
    /// whole drawing, and a result laid beside the copy it came from would
    /// otherwise share every number with it and be grouped with it.
    /// </summary>
    public static int HighestObject(Database db)
    {
        int highest = 0;
        using (Transaction tr = db.TransactionManager.StartTransaction())
        {
            BlockTable bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            BlockTableRecord ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            foreach (ObjectId id in ms)
            {
                if (tr.GetObject(id, OpenMode.ForRead) is Entity ent
                    && int.TryParse(PieceOf(ent), out int number) && number > highest)
                    highest = number;
            }
            tr.Commit();
        }
        return highest;
    }

    /// <summary>
    /// The piece an entity belongs to, or null for one belonging to none.
    ///
    /// Shared with the halo service, which buckets modelspace the same way so
    /// that one reading of the stamp serves both.
    ///
    /// XDATA carries a pair to a string: `name=text` where the value is a
    /// string, `name:=json` where it is anything else. The marker is required
    /// rather than inferred, because a panel id really is the string "P1" and
    /// guessing would hand it back as something else; an object id is always a
    /// number, so only `object:=` is one. Its text is taken as written, which
    /// is what makes the name match the one the server writes.
    ///
    /// Geometry the server does not own carries no AUTODRAW XDATA at all, and
    /// some that it does own has no `object` on purpose - the fabric roll and
    /// its margins, which must not move when a panel is dragged.
    /// </summary>
    internal static string PieceOf(Entity ent)
    {
        using (ResultBuffer rb = ent.GetXDataForApplication(DxfTransferService.OwnedAppId))
        {
            if (rb == null) return null;

            foreach (TypedValue value in rb)
            {
                if (value.TypeCode != 1000) continue;

                string pair = value.Value as string;
                if (pair == null || !pair.StartsWith(ObjectMarker, StringComparison.Ordinal)) continue;

                string number = pair.Substring(ObjectMarker.Length).Trim();
                return number.Length == 0 ? null : number;
            }
        }
        return null;
    }
}
