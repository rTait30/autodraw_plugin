using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;

namespace autodraw_plugin.Commands;

/// <summary>ADNAMEMESH: a name on every MPanel mesh that has none.</summary>
public class MeshCommands
{
    const string MPanelApp = "MELIAR_MPANEL";

    /// <summary>
    /// MPanel's Join Mesh leaves its mesh with no `Name =` entry, and a mesh
    /// flattened writes its name into each panel (`Model TL = M31s2,25,1`) -
    /// blank for a joined one, so two joined meshes in one drawing cannot be
    /// told apart. Run after Join Mesh and before flattening: each mesh with
    /// MPanel data and no name is given `Name = J1`, `J2` ... - skipping any
    /// name already used - appended after its own strings, which are kept as
    /// they were. A named mesh is left alone, so a second run changes nothing.
    /// </summary>
    [CommandMethod("ADNAMEMESH")]
    public void NameMeshes()
    {
        Document doc = Application.DocumentManager.MdiActiveDocument;
        Database db = doc.Database;
        int named = 0;
        using (Transaction tr = db.TransactionManager.StartTransaction())
        {
            var ms = (BlockTableRecord)tr.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(db), OpenMode.ForRead);
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var unnamed = new List<ObjectId>();
            foreach (ObjectId id in ms)
            {
                var ent = (Entity)tr.GetObject(id, OpenMode.ForRead);
                using ResultBuffer? data = ent.GetXDataForApplication(MPanelApp);
                if (data == null) continue;
                string? name = NameIn(data);
                if (name != null) used.Add(name);
                else if (ent is PolygonMesh) unnamed.Add(id);
            }

            int next = 1;
            foreach (ObjectId id in unnamed)
            {
                while (used.Contains($"J{next}")) next++;
                string name = $"J{next}";
                used.Add(name);

                var ent = (Entity)tr.GetObject(id, OpenMode.ForWrite);
                using ResultBuffer data = ent.GetXDataForApplication(MPanelApp);
                data.Add(new TypedValue((int)DxfCode.ExtendedDataAsciiString, $"Name = {name}"));
                ent.XData = data;  // replaces this application's data only
                named++;
            }
            tr.Commit();
        }
        doc.Editor.WriteMessage(named == 0
            ? "\nEvery MPanel mesh already has a name."
            : $"\nNamed {named} MPanel mesh{(named == 1 ? "" : "es")}.");
    }

    /// <summary>The value of a `Name = ...` string in MPanel's data, or null.</summary>
    static string? NameIn(ResultBuffer data)
    {
        foreach (TypedValue value in data)
        {
            if (value.TypeCode != (int)DxfCode.ExtendedDataAsciiString || value.Value is not string text) continue;
            int eq = text.IndexOf('=');
            if (eq > 0 && text[..eq].Trim().Equals("Name", StringComparison.OrdinalIgnoreCase))
            {
                string name = text[(eq + 1)..].Trim();
                return name.Length > 0 ? name : null;
            }
        }
        return null;
    }
}
