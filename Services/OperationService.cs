using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using autodraw_plugin.Models.Operations;

namespace autodraw_plugin.Services;

/// <summary>
/// The server's free operations: any drawing sent, the operation done, the
/// whole drawing handed back. No project, no record - so none of the record's
/// checks apply, and what was sent is what gets replaced.
/// </summary>
public static class OperationService
{
    // The list as last fetched, kept for the AutoCAD session: ADRUN needs it
    // only for a number, Part or a short name, and the server is not asked
    // again for every run. Fetched afresh by ADRUN List, by ADRECIPE, after a
    // recipe is saved, and when a name typed is not on it.
    private static OperationCatalogueDTO? held;

    public static async Task<OperationCatalogueDTO> Catalogue(bool fresh = false)
    {
        if (held != null && !fresh) return held;
        HttpResponseMessage response = await ApiService.Get("/operations");
        string body = await response.Content.ReadAsStringAsync();
        OperationCatalogueDTO listed = JsonConvert.DeserializeObject<OperationCatalogueDTO>(body) ?? new();
        // A refusal (logged out) is not kept as the list.
        if (response.IsSuccessStatusCode) held = listed;
        return listed;
    }

    /// <summary>
    /// Send a DXF to an operation with the answers so far. A refusal - a value
    /// still to ask for, a role the drawing lacks - comes back as a 422 worth
    /// reading, so the status is not thrown on.
    /// </summary>
    /// <summary>
    /// Run an operation free on a drawing. With `itemPaths`, what was selected
    /// for each item goes as that item's own drawing (`drawing_&lt;item&gt;`)
    /// in place of `dxfPath`, which may then be null. `start` and `facts` go on
    /// with a recipe from where it stopped for review (`Job.Paused`). `select`
    /// has the server ask for each item to be selected (`needs_selection`)
    /// before anything runs.
    /// </summary>
    public static async Task<OperationResultDTO> Run(string id, string? dxfPath, JObject inputs,
                                                     int objectFloor,
                                                     IDictionary<int, string>? itemPaths = null,
                                                     int start = 1, JToken? facts = null,
                                                     bool select = false)
    {
        var fields = new Dictionary<string, string>
        {
            // A designer is here to look, so a recipe stops after each step
            // it marks for review (`suggest_nest?`) instead of running on -
            // or after every operation, stepping through it (ADOPTIONS).
            ["pause"] = Pause,
            // Pieces come back numbered above every piece already in the
            // drawing, so none is grouped with one it is not part of.
            ["object_floor"] = objectFloor.ToString(),
            ["inputs"] = WithSkip(inputs).ToString(Formatting.None),
            // Back where it was made: this side places everything, beside
            // what was sent when stacking (OperationGridService.LayBeside).
            ["layout"] = "replace",
            ["direction"] = PluginSettings.Current.Direction.ToLowerInvariant(),
        };
        if (Job.AnswersFrom.HasValue) fields["project_id"] = Job.AnswersFrom.Value.ToString();
        if (select) fields["select"] = "1";
        if (start > 1) fields["start"] = start.ToString();
        if (facts != null && facts.Type != JTokenType.Null) fields["facts"] = facts.ToString(Formatting.None);
        // The states along the way, as deep as the designer asked to see them
        // when stacking, handed out apart (`states`) to be placed here.
        int depth = PluginSettings.Current.StepsDepth;
        if (depth != 0 && string.Equals(PluginSettings.Current.Layout, "Stack", StringComparison.OrdinalIgnoreCase))
        {
            fields["steps_depth"] = depth < 0 ? "all" : depth.ToString();
            fields["states"] = "1";
        }
        var files = new Dictionary<string, string>();
        if (itemPaths != null)
            foreach (var pair in itemPaths) files[$"drawing_{pair.Key}"] = pair.Value;
        else if (dxfPath != null)
            files["drawing"] = dxfPath;
        HttpResponseMessage response = await ApiService.PostDxfFiles(
            $"/operations/{Uri.EscapeDataString(id)}/run", files, fields);
        string body = await response.Content.ReadAsStringAsync();
        try
        {
            OperationResultDTO? result = JsonConvert.DeserializeObject<OperationResultDTO>(body);
            if (result != null)
            {
                if (!response.IsSuccessStatusCode && string.IsNullOrWhiteSpace(result.Error))
                    result.Error = "http_" + (int)response.StatusCode;
                return result;
            }
        }
        catch (JsonException)
        {
        }
        return new OperationResultDTO
        {
            Error = "http_" + (int)response.StatusCode,
            Message = $"HTTP {(int)response.StatusCode} ({response.ReasonPhrase}) - the response was not JSON.",
        };
    }

    /// <summary>
    /// The answers, with the items the run leaves out (Enter at a selection) as
    /// `skip_items`. Written into the answers themselves, which a stop keeps,
    /// so ADCONTINUE goes on leaving them out.
    /// </summary>
    private static JObject WithSkip(JObject inputs)
    {
        if (Job.RunSkip != null) inputs["skip_items"] = new JArray(Job.RunSkip);
        return inputs;
    }

    /// <summary>Where a recipe stops for the designer: after every operation, or only at a review.</summary>
    private static string Pause => PluginSettings.Current.StepThrough ? "each" : "reviews";

    /// <summary>
    /// How a job's drawing is asked for. The server places nothing: the
    /// drawing comes back where it was made, and - stacked or in a grid -
    /// every state along its history (`states`), each on the layers it was
    /// drawn on, for OperationGridService to lay out beside it. The server's
    /// own stacked `history` would flatten them onto one layer.
    /// </summary>
    private static Dictionary<string, string> LaidOut(int? projectId = null)
    {
        var fields = new Dictionary<string, string>
        {
            ["layout"] = "replace",
            ["direction"] = PluginSettings.Current.Direction.ToLowerInvariant(),
        };
        if (OperationGridService.Shown) fields["states"] = OperationGridService.StatesAsked;
        // The whole states this side keeps already come back without their
        // drawings (JobView.LayIn fills them in): only the new ones are sent.
        if (projectId.HasValue && OperationGridService.Shown && OperationGridService.StatesAsked == "full")
        {
            List<int> held = DrawingCache.FullHeld(projectId.Value);
            if (held.Count > 0) fields["held"] = string.Join(",", held);
        }
        return fields;
    }

    public static async Task<OperationResultDTO> ProjectDrawing(int projectId)
    {
        TempTiming.Start();
        string query = string.Join("&", LaidOut(projectId).Select(pair => pair.Key + "=" + pair.Value));
        HttpResponseMessage response = await ApiService.Get(
            $"/projects/{projectId}/operations/drawing?{query}");
        return await Timed(response);
    }

    /// <summary>
    /// Run an operation on the project, sending the drawing back with it where
    /// one is given. Refusals - a value to ask, a project moved on - come back
    /// readable rather than thrown. `start` goes on with a recipe from where it
    /// stopped (`Job.Paused`); unlike a free run no facts go with it, since the
    /// server kept what ran. `select` has the server ask for each item to be
    /// selected first (`needs_selection`); `itemPaths` is then what was selected
    /// for each, beside the rest of the drawing in `dxfPath`.
    /// </summary>
    public static async Task<OperationResultDTO> RunOnProject(
        int projectId, string id, string? dxfPath, JObject inputs, int? baseArtifact, int start = 1,
        IDictionary<int, string>? itemPaths = null, bool select = false, bool rerun = false)
    {
        TempTiming.Start();
        var fields = LaidOut(projectId);
        fields["inputs"] = WithSkip(inputs).ToString(Formatting.None);
        fields["pause"] = Pause;
        if (select) fields["select"] = "1";
        if (rerun) fields["rerun"] = "1";
        if (start > 1) fields["start"] = start.ToString();
        if (baseArtifact.HasValue) fields["base_artifact_id"] = baseArtifact.Value.ToString();
        string endpoint = $"/projects/{projectId}/operations/{Uri.EscapeDataString(id)}/runs";
        HttpResponseMessage response;
        if (itemPaths != null)
        {
            var files = itemPaths.ToDictionary(pair => $"drawing_{pair.Key}", pair => pair.Value);
            if (dxfPath != null) files["drawing"] = dxfPath;
            response = await ApiService.PostDxfFiles(endpoint, files, fields);
        }
        else
        {
            response = dxfPath == null
                ? await ApiService.PostForm(endpoint, fields)
                : await ApiService.PostDxf(endpoint, dxfPath, fields);
        }
        return await Timed(response);
    }

    /// <summary>Save the last `count` operations run on the project as the recipe `name`.</summary>
    public static async Task<RecipeSavedDTO> SaveRecipe(int projectId, string name, int count)
    {
        // As a form, which is read rather than thrown on when it is refused.
        return await ReadSaved(await ApiService.PostForm(
            $"/projects/{projectId}/recipes",
            new Dictionary<string, string> { ["name"] = name, ["count"] = count.ToString() }));
    }

    /// <summary>
    /// Save `steps`, a line as typed, as the recipe `name` - its next version
    /// where it is one already. The server reads the line; empty fields keep
    /// what the newest version had.
    /// </summary>
    public static async Task<RecipeSavedDTO> SaveRecipe(string name, string steps, string label,
                                                        string description)
    {
        return await ReadSaved(await ApiService.PostForm("/recipes", new Dictionary<string, string>
        {
            ["name"] = name,
            ["steps"] = steps,
            ["label"] = label,
            ["description"] = description,
        }));
    }

    private static async Task<RecipeSavedDTO> ReadSaved(HttpResponseMessage response)
    {
        // A recipe saved, or a new version of one, changes the list.
        held = null;
        string body = await response.Content.ReadAsStringAsync();
        try
        {
            RecipeSavedDTO? saved = JsonConvert.DeserializeObject<RecipeSavedDTO>(body);
            if (saved != null) return saved;
        }
        catch (JsonException)
        {
        }
        return new RecipeSavedDTO
        {
            Error = "http_" + (int)response.StatusCode,
            Message = $"HTTP {(int)response.StatusCode} ({response.ReasonPhrase}) - the response was not JSON.",
        };
    }

    /// <summary>
    /// One operation back or forward along the job's history; back `to` a
    /// drawing (its artifact id) goes straight to that earlier one.
    /// </summary>
    public static async Task<OperationResultDTO> Step(int projectId, bool forward, int? to = null,
                                                      int? baseArtifact = null, bool timed = true)
    {
        if (timed) TempTiming.Start();
        var fields = LaidOut(projectId);
        if (to.HasValue) fields["to"] = to.Value.ToString();
        if (baseArtifact.HasValue) fields["base_artifact_id"] = baseArtifact.Value.ToString();
        HttpResponseMessage response = await ApiService.PostForm(
            $"/projects/{projectId}/operations/{(forward ? "forward" : "back")}", fields);
        return await Timed(response);
    }

    /// <summary>
    /// The ways on from the drawing the job is at (`ways_on`, with the
    /// drawing's `artifact_id`): metadata only, nothing drawn or moved.
    /// </summary>
    public static async Task<OperationResultDTO> Next(int projectId) =>
        await Read(await ApiService.Get($"/projects/{projectId}/operations/next"));

    /// <summary>A job's reply read, the time spent waiting on the server and reading it lapped.</summary>
    private static async Task<OperationResultDTO> Timed(HttpResponseMessage response)
    {
        TempTiming.Lap("server");
        OperationResultDTO read = await Read(response);
        TempTiming.Lap("read reply");
        return read;
    }

    /// <summary>
    /// Write a note on the project's run, against the drawing it is at, for one
    /// item or (null) the whole job. The reply is the run's log.
    /// </summary>
    public static async Task<RunLogDTO> AddNote(int projectId, string text, int? itemId)
    {
        var fields = new Dictionary<string, string> { ["text"] = text };
        if (itemId.HasValue) fields["item_id"] = itemId.Value.ToString();
        return await ReadLog(await ApiService.PostForm($"/projects/{projectId}/operations/notes", fields));
    }

    /// <summary>Delete every run of the project, with its drawings and notes (ADRESET).</summary>
    public static async Task<ResetDTO> Reset(int projectId)
    {
        HttpResponseMessage response = await ApiService.PostForm(
            $"/projects/{projectId}/operations/reset", new Dictionary<string, string>());
        string body = await response.Content.ReadAsStringAsync();
        try
        {
            ResetDTO? reset = JsonConvert.DeserializeObject<ResetDTO>(body);
            if (reset != null)
            {
                if (!response.IsSuccessStatusCode && string.IsNullOrWhiteSpace(reset.Error))
                    reset.Error = "http_" + (int)response.StatusCode;
                return reset;
            }
        }
        catch (JsonException)
        {
        }
        return new ResetDTO
        {
            Error = "http_" + (int)response.StatusCode,
            Message = $"HTTP {(int)response.StatusCode} ({response.ReasonPhrase}) - the response was not JSON.",
        };
    }

    /// <summary>
    /// Whether the job is there, asked without touching it: its operation
    /// endpoints make it a run the first time they are used, even to read.
    /// Throws on a job that is not (404), as every Get does.
    /// </summary>
    public static async Task ProjectExists(int projectId)
    {
        await ApiService.Get($"/project/{projectId}");
    }

    /// <summary>The project's run log: each operation with what it said and what people wrote.</summary>
    public static async Task<RunLogDTO> Log(int projectId)
    {
        return await ReadLog(await ApiService.Get($"/projects/{projectId}/operations/log"));
    }

    private static async Task<RunLogDTO> ReadLog(HttpResponseMessage response)
    {
        string body = await response.Content.ReadAsStringAsync();
        try
        {
            RunLogDTO? log = JsonConvert.DeserializeObject<RunLogDTO>(body);
            if (log != null)
            {
                if (!response.IsSuccessStatusCode && string.IsNullOrWhiteSpace(log.Error))
                    log.Error = "http_" + (int)response.StatusCode;
                return log;
            }
        }
        catch (JsonException)
        {
        }
        return new RunLogDTO
        {
            Error = "http_" + (int)response.StatusCode,
            Message = $"HTTP {(int)response.StatusCode} ({response.ReasonPhrase}) - the response was not JSON.",
        };
    }

    private static async Task<OperationResultDTO> Read(HttpResponseMessage response)
    {
        string body = await response.Content.ReadAsStringAsync();
        try
        {
            OperationResultDTO? result = JsonConvert.DeserializeObject<OperationResultDTO>(body);
            if (result != null)
            {
                if (!response.IsSuccessStatusCode && string.IsNullOrWhiteSpace(result.Error))
                    result.Error = "http_" + (int)response.StatusCode;
                return result;
            }
        }
        catch (JsonException)
        {
        }
        return new OperationResultDTO
        {
            Error = "http_" + (int)response.StatusCode,
            Message = $"HTTP {(int)response.StatusCode} ({response.ReasonPhrase}) - the response was not JSON.",
        };
    }

    /// <summary>
    /// Write the given entities out to a DXF. The same as a submission's
    /// export, but of a selection rather than the whole of modelspace. A state
    /// laid in beside others carries its placement mark, which never goes to
    /// the server; on a loaded job the entity is first moved back by it, so
    /// the server sees the drawing where it made it. The drawing on screen is
    /// left where it is.
    /// </summary>
    public static void Export(Database db, ObjectIdCollection ids, string path)
    {
        using (Database dest = new Database(true, true))
        {
            if (ids.Count > 0)
            {
                ObjectId destOwner;
                using (Transaction tr = dest.TransactionManager.StartTransaction())
                {
                    BlockTable bt = (BlockTable)tr.GetObject(dest.BlockTableId, OpenMode.ForRead);
                    destOwner = bt[BlockTableRecord.ModelSpace];
                    tr.Commit();
                }
                db.WblockCloneObjects(ids, destOwner, new IdMapping(), DuplicateRecordCloning.Replace, false);

                using (Transaction tr = dest.TransactionManager.StartTransaction())
                {
                    var ms = (BlockTableRecord)tr.GetObject(destOwner, OpenMode.ForRead);
                    foreach (ObjectId id in ms)
                    {
                        var ent = (Entity)tr.GetObject(id, OpenMode.ForWrite);
                        if (OperationGridService.PlacedOf(ent) is not { } mark) continue;
                        if (Job.IsLoaded && !mark.at.IsZeroLength())
                            ent.TransformBy(Matrix3d.Displacement(-mark.at));
                        // Naming an application alone removes its data.
                        ent.XData = new ResultBuffer(new TypedValue((int)DxfCode.ExtendedDataRegAppName,
                                                                    OperationGridService.PlacedApp));
                    }
                    tr.Commit();
                }
            }
            // R2000 or later, so groups survive - see PieceGroupService.
            dest.DxfOut(path, 16, DwgVersion.Current);
        }
    }

    /// <summary>Erase exactly what was sent, for the drawing that comes back to replace.</summary>
    public static int Erase(Transaction tr, IEnumerable<ObjectId> ids)
    {
        int erased = 0;
        foreach (ObjectId id in ids)
        {
            if (id.IsErased) continue;
            ((Entity)tr.GetObject(id, OpenMode.ForWrite)).Erase();
            erased++;
        }
        return erased;
    }
}
