using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;
using Newtonsoft.Json.Linq;
using autodraw_plugin.Models.Operations;
using autodraw_plugin.Services;

using Exception = System.Exception;

namespace autodraw_plugin.Commands;

/// <summary>
/// ADRUN and ADCONTINUE: running the server's operations and recipes, and going on
/// with one that stopped for a person.
///
/// Where a run goes depends only on the open job (ADOPEN):
/// - a job loaded: on the job, from its drawing as the server has it, or from
///   what is selected, which becomes its drawing; the job answering what it
///   can, the result kept on its history and laid in after what is there;
/// - a job attached, or none: on what is selected (Enter for the whole
///   drawing), the result replacing exactly that (Layout Replace) or drawn
///   beside it (Stack). An attached job answers what it can and has a line
///   written in its log; with none, everything is asked and nothing kept.
///
/// A recipe stops after a step marked for review, or after every operation
/// (ADOPTIONS Pause Each), and ADCONTINUE goes on from there.
/// </summary>
public class RunCommands
{
    [CommandMethod("ADRUN", CommandFlags.UsePickSet)]
    public async void Run()
    {
        Document doc = Application.DocumentManager.MdiActiveDocument;
        Editor ed = doc.Editor;
        if (!Prompts.LoggedIn(ed)) return;
        // What was selected before ADRUN, read before anything is asked. A
        // free run sends it without asking; on a loaded job it is not used,
        // since what is sent there becomes the job's whole drawing.
        ObjectId[]? preselected = Job.IsLoaded ? null : Prompts.Preselected(ed, doc.Database);
        // Every item, unless one is left out at a selection during this run.
        Job.RunSkip = null;
        try
        {
            Prompts.Choice? chosen = await Prompts.ChooseOperation(ed);
            if (chosen == null) { ed.WriteMessage("\nCancelled."); return; }
            // Again repeats the answers, not what the last run left out.
            chosen.Inputs.Remove("skip_items");

            // A new run: whatever was waiting is given up.
            Job.Paused = null;
            // Started part way into a recipe (Part): on a loaded job, the step
            // is run again from the drawing it was last run on, the server's
            // own, as a new branch; elsewhere on what is selected, from that
            // step, as any run is.
            bool part = chosen.Start > 1;
            if (Job.IsLoaded)
                await OnJob(doc, Job.ProjectId!.Value, chosen.Name, chosen.Inputs, chosen.Start,
                            rerun: part);
            else
                await Free(doc, chosen.Name, chosen.Inputs, chosen.Start, null,
                           preselected: preselected);
        }
        catch (Exception ex)
        {
            ed.WriteMessage($"\nError: {ex.Message}");
        }
        JobView.Report(ed);
    }

    /// <summary>
    /// Go on with the run that stopped for a person: the recipe runs on from
    /// the step after the stop. On a loaded job, what is selected - the
    /// drawing as the person changed it - goes back as the job's drawing, or
    /// nothing, to go on from the drawing as the server has it. Otherwise each
    /// of an attached job's items is selected first, with whatever was added
    /// to it while stopped - nothing new is given to an item unless it is
    /// selected for it. Refused there, it still waits at the same place, to
    /// be changed and gone on with again.
    /// </summary>
    [CommandMethod("ADCONTINUE")]
    public async void Go()
    {
        Document doc = Application.DocumentManager.MdiActiveDocument;
        Editor ed = doc.Editor;
        if (!Prompts.LoggedIn(ed)) return;

        PausedRun? paused = Job.Paused;
        if (paused == null && Job.IsLoaded && Job.GoesOn is PausedRun on)
        {
            // Nothing waiting here, but a recipe's step made this drawing: go
            // on with that recipe from the step after, from this drawing as it
            // is now - a new branch where it was gone on from before.
            string branch = Job.WaysOn.Count > 0 ? ", as a new branch from here" : "";
            string? go = Prompts.AskKeyword(ed,
                $"Go on with {on.Name} from step {on.Next} of {on.Steps}{branch}", "Yes", "Yes", "No");
            if (go != "Yes") return;
            paused = on;
        }
        if (paused == null)
        {
            ed.WriteMessage("\nNothing is waiting. " + Job.Status());
            return;
        }
        // Going on is not a run of its own: ADRUN Again stays what ADRUN ran.
        LastRun? last = Job.Last;
        // What the run left out stays left out; an item left out at a
        // selection here joins it.
        Job.RunSkip = paused.Inputs["skip_items"] is JArray left
            ? left.Select(item => (int)item).ToList() : null;
        try
        {
            if (paused.ProjectId.HasValue)
            {
                if (!Job.IsLoaded || Job.ProjectId != paused.ProjectId)
                {
                    ed.WriteMessage($"\nThe run waiting is job {paused.ProjectId}'s: ADOPEN {paused.ProjectId} and Load it first.");
                    return;
                }
                await OnJob(doc, paused.ProjectId.Value, paused.Name, paused.Inputs, paused.Next);
            }
            else
            {
                // Items to select are a job's: with none attached, what is
                // selected goes, as on any free run.
                await Free(doc, paused.Name, paused.Inputs, paused.Next, paused.Facts,
                           select: Job.AnswersFrom.HasValue);
            }
        }
        catch (Exception ex)
        {
            ed.WriteMessage($"\nError: {ex.Message}");
        }
        Job.Last = last;
        JobView.Report(ed);
    }

    /// <summary>
    /// A free run: what is selected goes up, the result is laid in, and an
    /// attached job is told in its log what ran. With `select`, each of the
    /// job's items is selected in turn instead, when the server asks. With
    /// `preselected`, that is sent and nothing is asked.
    /// </summary>
    private static async Task Free(Document doc, string name, JObject inputs, int start, JToken? facts,
                                   bool select = false, ObjectId[]? preselected = null)
    {
        Editor ed = doc.Editor;
        Database db = doc.Database;
        ObjectId[]? sent = select ? Array.Empty<ObjectId>()
                         : preselected ?? Prompts.SelectToSend(ed, db);
        if (sent == null) { ed.WriteMessage("\nCancelled."); return; }

        string path = Path.Combine(Path.GetTempPath(), $"autodraw_op_{Guid.NewGuid():N}.dxf");
        try
        {
            using (doc.LockDocument())
            {
                // An ObjectIdCollection made from an empty array throws, so
                // nothing is sent as an empty collection.
                OperationService.Export(db, sent.Length > 0 ? new ObjectIdCollection(sent)
                                                            : new ObjectIdCollection(), path);
            }
            if (!select)
                ed.WriteMessage(start > 1
                    ? $"\nSending {sent.Length} entities to {name} from step {start}..."
                    : $"\nSending {sent.Length} entities to {name}...");
            OperationResultDTO? result = await SendAndLayIn(doc, name, sent, path, inputs, start, facts,
                                                            select);
            if (result == null || !string.IsNullOrEmpty(result.Error)) return;
            Job.Last = new LastRun { Name = name, Inputs = (JObject)inputs.DeepClone(), Start = start };

            // The drawing is the person's own, so only the log keeps the run.
            if (Job.Mode == JobMode.Attached && Job.ProjectId.HasValue)
            {
                string ran = result.Ran is { Count: > 1 } ? string.Join(", ", result.Ran) : name;
                string said = string.IsNullOrWhiteSpace(result.Notes) ? "" : ": " + result.Notes;
                RunLogDTO log = await OperationService.AddNote(
                    Job.ProjectId.Value, select ? $"[ADCONTINUE] {ran} on the items selected{said}"
                                                : $"[ADRUN] {ran} on {sent.Length} entities{said}", null);
                if (!string.IsNullOrEmpty(log.Error))
                    ed.WriteMessage($"\nNot written in the job's log: {log.Message ?? log.Error}");
            }
        }
        finally
        {
            try { File.Delete(path); } catch (IOException) { }
        }
    }

    /// <summary>
    /// Send what was exported to `path` and lay the result in: answering what
    /// the server asks, selecting each item where it asks that, then replacing
    /// what was sent or drawing beside it. A recipe that stops is held as
    /// `Job.Paused`. Null when cancelled; the reply, refused or not, otherwise.
    /// </summary>
    private static async Task<OperationResultDTO?> SendAndLayIn(
        Document doc, string chosen, ObjectId[] sent, string path, JObject inputs, int start,
        JToken? facts, bool select = false)
    {
        Editor ed = doc.Editor;
        Database db = doc.Database;
        Dictionary<int, string>? itemPaths = null;
        try
        {
            // The server keeps nothing between calls, so each answer goes up
            // with the drawing again until it has all it asked for. Where the
            // job has several items and nothing sent says which is which, each
            // item is selected - or left out - and goes up as its own drawing.
            int floor = PieceGroupService.HighestObject(db);
            OperationResultDTO result = await OperationService.Run(chosen, path, inputs, floor,
                                                                   null, start, facts, select);
            while (true)
            {
                if (result.Error == "needs_input" && result.Inputs != null)
                {
                    Prompts.SayStep(ed, result);
                    if (!Prompts.Ask(ed, result.Inputs, inputs)) { ed.WriteMessage("\nCancelled."); return null; }
                }
                else if (result.Error == "needs_selection" && result.Items != null && itemPaths == null)
                {
                    Prompts.SayStep(ed, result);
                    itemPaths = SelectEachItem(doc, result.Items, out ObjectId[] selected);
                    if (itemPaths == null) { ed.WriteMessage("\nCancelled."); return null; }
                    sent = selected;
                }
                else if (result.Error == "needs_drawing" && sent.Length == 0)
                {
                    // The step goes on over the whole job: the drawing to go
                    // on with is selected once, not item by item.
                    Prompts.SayStep(ed, result);
                    ObjectId[]? whole = Prompts.SelectToSend(ed, db);
                    if (whole == null) { ed.WriteMessage("\nCancelled."); return null; }
                    if (whole.Length == 0) { Prompts.SayNothingToSend(ed); return null; }
                    using (doc.LockDocument())
                    {
                        OperationService.Export(db, new ObjectIdCollection(whole), path);
                    }
                    sent = whole;
                }
                else break;
                result = await OperationService.Run(chosen, path, inputs, floor, itemPaths, start, facts);
            }

            foreach (string line in result.Interpreted ?? new List<string>())
                ed.WriteMessage("\n  " + line);

            if (!string.IsNullOrEmpty(result.Error))
            {
                Prompts.SayStep(ed, result);
                ed.WriteMessage($"\nStopped: {result.Message ?? result.Error}");
                // Going on from a review, the check after it found the change
                // wrong: the run waits where it was, to be changed again.
                return result;
            }
            Prompts.SayRan(ed, result);

            bool replacing = !string.Equals(PluginSettings.Current.Layout, "Stack",
                                            StringComparison.OrdinalIgnoreCase);
            int erased = 0, imported;
            using (doc.LockDocument())
            {
                if (replacing)
                {
                    using (Transaction tr = db.TransactionManager.StartTransaction())
                    {
                        erased = OperationService.Erase(tr, sent);
                        tr.Commit();
                    }
                }

                // The result comes back where it was made. Stacking, this side
                // moves it - and any states along the way, as pictures - beside
                // what was sent, so it is found among what is new.
                var before = new HashSet<ObjectId>(Prompts.AllOfModelspace(db));
                imported = DxfTransferService.ImportBase64(db, result.Drawing ?? "");
                if (!replacing)
                {
                    List<ObjectId> made = Prompts.AllOfModelspace(db).Where(id => !before.Contains(id)).ToList();
                    OperationGridService.LayBeside(db, sent, result.States, made,
                                                   PluginSettings.Current.Direction, result.Caption);
                }

                // Cloned in with new handles, so the pieces need their groups
                // made again - see PieceGroupService.
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    PieceGroupService.Rebuild(tr, db);
                    tr.Commit();
                }
            }
            ed.Regen();

            Prompts.SayNotes(ed, result);
            ed.WriteMessage(replacing
                ? $"\nReplaced {erased} with {imported}."
                : $"\nDrew {imported} beside what was sent.");
            JobView.Hold(result, chosen, inputs, null);
            return result;
        }
        finally
        {
            foreach (string part in itemPaths?.Values ?? Enumerable.Empty<string>())
            {
                try { File.Delete(part); } catch (IOException) { }
            }
        }
    }

    /// <summary>
    /// An item nothing was selected for: left out of the rest of the run, as
    /// `Job.RunSkip`, which goes with every request as `skip_items` - so the
    /// steps after, and ADCONTINUE going on from a stop, pass over it and keep what is
    /// drawn of it as it is.
    /// </summary>
    private static void LeaveOut(Editor ed, int item, string label)
    {
        Job.RunSkip ??= new List<int>();
        if (!Job.RunSkip.Contains(item)) Job.RunSkip.Add(item);
        ed.WriteMessage($"\n{label} is left out of the rest of this run.");
    }

    /// <summary>
    /// Select the geometry of each of the job's items in turn, Enter to leave an
    /// item out of the rest of the run, each exported to a DXF of its own. Null
    /// when cancelled or when nothing at all was selected. `picked` is
    /// everything selected, which the result replaces.
    /// </summary>
    private static Dictionary<int, string>? SelectEachItem(Document doc,
                                                           List<SelectionItemDTO> items,
                                                           out ObjectId[] picked)
    {
        Editor ed = doc.Editor;
        Database db = doc.Database;
        var paths = new Dictionary<int, string>();
        var all = new List<ObjectId>();
        picked = Array.Empty<ObjectId>();
        foreach (SelectionItemDTO item in items)
        {
            // Left out earlier in the run: not asked again.
            if (Job.RunSkip?.Contains(item.Item) == true) continue;
            string label = item.Label ?? $"item {item.Item + 1}";
            PromptSelectionResult chosen = ed.GetSelection(new PromptSelectionOptions
            {
                MessageForAdding = $"\nSelect {label}, or Enter to leave it out of the rest of this run: ",
            });
            if (chosen.Status == PromptStatus.Error) { LeaveOut(ed, item.Item, label); continue; }
            if (chosen.Status != PromptStatus.OK)
            {
                foreach (string made in paths.Values) { try { File.Delete(made); } catch (IOException) { } }
                return null;
            }

            ObjectId[] kept = Prompts.Sendable(ed, db, chosen.Value.GetObjectIds());
            if (kept.Length == 0) { LeaveOut(ed, item.Item, label); continue; }

            string path = Path.Combine(Path.GetTempPath(), $"autodraw_item_{Guid.NewGuid():N}.dxf");
            using (doc.LockDocument())
            {
                OperationService.Export(db, new ObjectIdCollection(kept), path);
            }
            paths[item.Item] = path;
            all.AddRange(kept);
        }
        if (paths.Count == 0)
        {
            ed.WriteMessage("\nNothing was selected for any item.");
            return null;
        }
        picked = all.ToArray();
        return paths;
    }

    /// <summary>
    /// Run on the loaded job from step `start`. Nothing is sent unless it is
    /// selected: Enter runs from the job's drawing as the server has it, and a
    /// selection goes back as the job's drawing - anything of the job not
    /// selected is gone from it. With `rerun` (ADRUN Part) nothing is asked or
    /// sent: the server goes back to the drawing step `start` was last run on
    /// and runs from there, as a new branch. The job answers what it can and
    /// anything else is asked; what ran is kept on its history even where the
    /// recipe stops part way, held then as `Job.Paused`. Where the server asks
    /// (`needs_selection`), each item is selected and goes as its own drawing,
    /// the rest of what was sent beside. The result is laid in after what is
    /// there (JobView.LayIn).
    /// </summary>
    private static async Task OnJob(Document doc, int projectId, string chosen, JObject inputs, int start,
                                    bool rerun = false)
    {
        Editor ed = doc.Editor;
        Database db = doc.Database;
        string path = Path.Combine(Path.GetTempPath(), $"autodraw_op_{Guid.NewGuid():N}.dxf");
        Dictionary<int, string>? itemPaths = null;
        try
        {
            ObjectId[] sent = Array.Empty<ObjectId>();
            if (!rerun)
            {
                ObjectId[]? picked = Prompts.SelectForJob(ed, db);
                if (picked == null) { ed.WriteMessage("\nCancelled."); return; }
                sent = picked;
            }
            if (sent.Length > 0)
                using (doc.LockDocument())
                {
                    OperationService.Export(db, new ObjectIdCollection(sent), path);
                }
            string from = sent.Length > 0 ? $"{sent.Length} entities selected" : "the job's drawing";
            ed.WriteMessage(start > 1
                ? $"\nGoing on with {chosen} on job {projectId} from step {start}, from {from}..."
                : $"\nRunning {chosen} on job {projectId} from {from}...");

            OperationResultDTO result = await OperationService.RunOnProject(
                projectId, chosen, sent.Length > 0 ? path : null, inputs, Job.CurrentArtifact, start, null,
                false, rerun);
            while (true)
            {
                if (result.Error == "needs_input" && result.Inputs != null)
                {
                    // The drawing is kept with the first call; answers go without it.
                    Job.CurrentArtifact = result.ArtifactId;
                    Prompts.SayStep(ed, result);
                    if (!Prompts.Ask(ed, result.Inputs, inputs)) { ed.WriteMessage("\nCancelled."); return; }
                    result = await OperationService.RunOnProject(
                        projectId, chosen, null, inputs, Job.CurrentArtifact, start);
                }
                else if (result.Error == "needs_selection" && result.Items != null && itemPaths == null)
                {
                    // Asked by an operation after the drawing was kept, it goes
                    // again from there.
                    if (result.ArtifactId.HasValue) Job.CurrentArtifact = result.ArtifactId;
                    Prompts.SayStep(ed, result);
                    itemPaths = SelectEachItem(doc, result.Items, out ObjectId[] selected);
                    if (itemPaths == null) { ed.WriteMessage("\nCancelled."); return; }
                    var each = new HashSet<ObjectId>(selected);
                    ObjectId[] rest = sent.Where(id => !each.Contains(id)).ToArray();
                    using (doc.LockDocument())
                    {
                        OperationService.Export(db, rest.Length > 0 ? new ObjectIdCollection(rest)
                                                                    : new ObjectIdCollection(), path);
                    }
                    result = await OperationService.RunOnProject(
                        projectId, chosen, path, inputs, Job.CurrentArtifact, start, itemPaths);
                }
                else break;
            }

            foreach (string line in result.Interpreted ?? new List<string>())
                ed.WriteMessage("\n  " + line);
            if (!string.IsNullOrEmpty(result.Error))
            {
                Prompts.SayStep(ed, result);
                ed.WriteMessage($"\nStopped: {result.Message ?? result.Error}");
                if (result.Error == "stale")
                    ed.WriteMessage($"\nThe job moved on elsewhere: ADOPEN {projectId} to lay it in again.");
                // Refused going on from a stop: the drawing sent is kept, and
                // the run still waits there.
                else if (result.ArtifactId.HasValue)
                    Job.CurrentArtifact = result.ArtifactId;
                return;
            }

            JobView.LayIn(doc, result);
            Prompts.SayRan(ed, result);
            Prompts.SayNotes(ed, result);
            JobView.Hold(result, chosen, inputs, projectId);
            Job.Last = new LastRun { Name = chosen, Inputs = (JObject)inputs.DeepClone(), Start = start };
        }
        finally
        {
            try { File.Delete(path); } catch (IOException) { }
            foreach (string part in itemPaths?.Values ?? Enumerable.Empty<string>())
            {
                try { File.Delete(part); } catch (IOException) { }
            }
        }
    }
}
