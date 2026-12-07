using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Newtonsoft.Json.Linq;
using autodraw_plugin.Models.Operations;
using autodraw_plugin.Services;

namespace autodraw_plugin.Commands;

/// <summary>
/// Showing the open job: laying its drawing in, and saying where it stands.
/// Every command that changes what is drawn ends here, so they all end the
/// same way - see AGENTS.md, "The redraw contract".
/// </summary>
internal static class JobView
{
    /// <summary>
    /// Replace the drawing with the job's as just sent: everything but the
    /// decoration goes, the drawing comes in, and its history beside it - the
    /// pictures of each state on their own layers, stacked or in a grid.
    /// What the reply says of the job is taken as the job's state, the run
    /// waiting on a person included.
    /// </summary>
    public static void LayIn(Document doc, OperationResultDTO drawn)
    {
        Database db = doc.Database;
        PluginSettings settings = PluginSettings.Current;

        // A whole state is kept once sent, and one the server was told is
        // kept comes without its drawing: each is laid in from its file.
        if (Job.ProjectId.HasValue && drawn.States != null)
            foreach (OperationStateDTO state in drawn.States)
            {
                if (state.Held) state.Path = DrawingCache.FindFull(Job.ProjectId.Value, state.ArtifactId);
                else if (!string.IsNullOrEmpty(state.Drawing) && OperationGridService.StatesAsked == "full")
                {
                    state.Path = DrawingCache.KeepFull(Job.ProjectId.Value, state.ArtifactId, state.Drawing);
                    if (state.Path != null) state.Drawing = null;
                }
            }
        // The drawing in hand, held, is the newest state kept. Gone from the
        // cache since it was asked for, nothing is erased: lay the job in again.
        string? live = drawn.DrawingHeld && Job.ProjectId.HasValue && drawn.ArtifactId.HasValue
            ? DrawingCache.FindFull(Job.ProjectId.Value, drawn.ArtifactId.Value)
            : null;
        if (drawn.DrawingHeld && live == null)
        {
            if (Job.ProjectId.HasValue) DrawingCache.Forget(Job.ProjectId.Value);
            doc.Editor.WriteMessage($"\nThe kept copy of drawing {drawn.ArtifactId} is missing; nothing was changed. "
                                    + $"ADOPEN {Job.ProjectId} and Load it again.");
            return;
        }
        TempTiming.Lap("cache");

        // Stacked, the pictures of earlier states stay to be laid out again
        // (OperationGridService.Lay keeps the ones still wanted).
        bool stacked = OperationGridService.Shown && !settings.OperationsGrid;
        using (doc.LockDocument())
        {
            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                DxfTransferService.EraseAllExcept(tr, db, AutoDrawVisualizer.DecorationLayers, keepPictures: stacked);
                AutoDrawVisualizer.EnsureLayer(tr, db, GridService.HistoryLayer);
                AutoDrawVisualizer.ClearLayer(tr, db, GridService.HistoryLayer);
                AutoDrawVisualizer.ClearLayer(tr, db, AutoDrawVisualizer.CaptionLayer);
                tr.Commit();
            }
            TempTiming.Lap("erase");
            TempTiming.Mute();
            if (live != null) DxfTransferService.ImportFile(db, live);
            else DxfTransferService.ImportBase64(db, drawn.Drawing ?? "");
            if (!string.IsNullOrEmpty(drawn.History)) DxfTransferService.ImportBase64(db, drawn.History);
            TempTiming.Unmute();
            TempTiming.Lap("lay in the drawing");
            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                PieceGroupService.Rebuild(tr, db);
                tr.Commit();
            }
            TempTiming.Lap("groups");
            // Stacked or in a grid, the server sent the drawing where it was
            // made and every state along its history, laid out here on the
            // layers each was drawn on - stacked, from the first at the origin,
            // the drawing moved on after them, and back again when it is sent.
            Job.Shift = OperationGridService.Shown
                ? OperationGridService.Lay(doc, drawn.States, settings.Direction,
                                           byItem: settings.OperationsGrid,
                                           current: drawn.ArtifactId)
                : OperationGridService.Placement.None;
        }
        doc.Editor.Regen();
        TempTiming.Lap("regen");
        if (settings.Timing) doc.Editor.WriteMessage(TempTiming.Report());

        Adopt(drawn);
    }

    /// <summary>
    /// What a reply says of the job taken as the job's state - where it is,
    /// its history and ways on, and the run waiting on a person - without
    /// laying anything in: LayIn ends here, and ADBACK comes here alone when
    /// what it laid in from the cache is what the server has.
    /// </summary>
    public static void Adopt(OperationResultDTO drawn)
    {
        Job.CurrentArtifact = drawn.ArtifactId;
        Job.At = drawn.HistoryNotes?.LastOrDefault()?.Value<string>("operation") ?? drawn.Operation;
        if (drawn.States != null)
            Job.Items = drawn.States.Where(state => state.ItemId.HasValue)
                .Select(state => state.ItemId!.Value).Distinct().OrderBy(id => id).ToList();
        Job.History = drawn.HistoryNotes ?? new List<JObject>();
        Job.States = (drawn.States ?? new List<OperationStateDTO>()).Select(Bare).ToList();
        Job.WaysOn = drawn.WaysOn ?? new List<WayOnDTO>();

        // The run says where it waits for a person, whoever stopped it - this
        // AutoCAD before a restart, another machine, or a save drawn up to a
        // step done by hand. A run run since says so again (Hold) after this.
        if (drawn.Waiting != null)
            Job.Paused = new PausedRun
            {
                ProjectId = Job.ProjectId, Name = drawn.Waiting.Name,
                Inputs = drawn.Waiting.Inputs ?? new JObject(), Next = drawn.Waiting.Next,
                Step = drawn.Waiting.Step, Steps = drawn.Waiting.Steps, Message = drawn.Waiting.Message,
            };
        else if (Job.Paused?.ProjectId != null)
            Job.Paused = null;
        Job.GoesOn = drawn.GoesOn == null ? null : new PausedRun
        {
            ProjectId = Job.ProjectId, Name = drawn.GoesOn.Name,
            Inputs = drawn.GoesOn.Inputs ?? new JObject(), Next = drawn.GoesOn.Next,
            Step = drawn.GoesOn.Step, Steps = drawn.GoesOn.Steps,
        };
    }

    /// <summary>
    /// The drawing one operation back on the history last laid in: the
    /// nearest earlier one that completes an operation, as the server goes
    /// back. Null where there is none, or no history.
    /// </summary>
    public static int? OneBack()
    {
        for (int i = Job.History.Count - 2; i >= 0; i--)
            if (!(Job.History[i].Value<bool?>("partial") ?? false))
                return Job.History[i].Value<int?>("artifact_id");
        return null;
    }

    /// <summary>
    /// The job as it was at an earlier drawing on the history last laid in,
    /// from what is kept, to lay in before the server is asked - each state
    /// held, so laid in from its file. Null where it cannot be: not stacked,
    /// not on that history, or a drawing it needs not kept.
    /// </summary>
    public static OperationResultDTO? FromCache(int target)
    {
        if (!Job.ProjectId.HasValue || !OperationGridService.Shown || OperationGridService.StatesAsked != "full")
            return null;
        int project = Job.ProjectId.Value;
        int noted = Job.History.FindIndex(note => note.Value<int?>("artifact_id") == target);
        int stated = Job.States.FindIndex(state => state.ArtifactId == target);
        if (noted < 0 || stated < 0 || DrawingCache.FindFull(project, target) == null) return null;
        List<OperationStateDTO> states = Job.States.Take(stated + 1).Select(Bare).ToList();
        foreach (OperationStateDTO state in states)
        {
            if (state.Source == "operation" && DrawingCache.FindFull(project, state.ArtifactId) == null) return null;
            state.Held = true;
        }
        return new OperationResultDTO
        {
            ArtifactId = target,
            DrawingHeld = true,
            States = states,
            HistoryNotes = Job.History.Take(noted + 1).ToList(),
        };
    }

    /// <summary>A state as listed, without its drawing.</summary>
    private static OperationStateDTO Bare(OperationStateDTO state) => new()
    {
        ArtifactId = state.ArtifactId, Operation = state.Operation, Recipe = state.Recipe,
        Source = state.Source, ItemId = state.ItemId, Partial = state.Partial,
    };

    /// <summary>
    /// A run that stopped part way is held, with what it needs to go on, until
    /// the designer has looked and runs ADCONTINUE; one that ran through leaves
    /// nothing waiting.
    /// </summary>
    public static void Hold(OperationResultDTO result, string chosen, JObject inputs, int? projectId)
    {
        if (result.Paused == null)
        {
            Job.Paused = null;
            return;
        }
        Job.Paused = new PausedRun
        {
            ProjectId = projectId, Name = chosen, Inputs = inputs, Next = result.Paused.Next,
            Step = result.Paused.Step, Steps = result.Paused.Steps, Message = result.Paused.Message,
            // A free run's server keeps nothing, so it is handed what it settled.
            Facts = projectId.HasValue ? null : result.Facts,
        };
    }

    /// <summary>What is waiting, if anything, and the one line of where things stand.</summary>
    public static void Report(Editor ed)
    {
        PausedRun? paused = Job.Paused;
        if (paused != null)
            ed.WriteMessage($"\n{paused.Name} stopped after step {paused.Step} of {paused.Steps}: "
                            + (paused.Message ?? "review the drawing, change it if need be."));
        ed.WriteMessage("\n" + Job.Status());
    }
}
