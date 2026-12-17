using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;
using autodraw_plugin.Models.Operations;
using autodraw_plugin.Services;

using Exception = System.Exception;

namespace autodraw_plugin.Commands;

/// <summary>
/// The open job: opening and closing it, where it stands, moving along its
/// history, its log, and the options every run follows.
/// </summary>
public class JobCommands
{
    /// <summary>
    /// Open a job by its number, or Enter to close the one open.
    ///
    /// Load lays the job's own drawing in, replacing the drawing - for a job
    /// the server draws, whose history ADBACK, ADFORWARD and ADCONTINUE then work
    /// along, and which says if a run waits on a person. Attach leaves the
    /// drawing as it is: the job only answers what runs ask and keeps the log
    /// - for a job drawn by hand that wants an operation here and there.
    /// </summary>
    [CommandMethod("ADOPEN")]
    public async void Open()
    {
        Document doc = Application.DocumentManager.MdiActiveDocument;
        Editor ed = doc.Editor;
        if (!Prompts.LoggedIn(ed)) return;

        PromptResult said = ed.GetString(new PromptStringOptions(Job.IsOpen
            ? $"\nJob number, or Enter to close job {Job.ProjectId}: "
            : "\nJob number: ") { AllowSpaces = false });
        if (said.Status != PromptStatus.OK) return;
        string typed = said.StringResult.Trim();
        if (typed.Length == 0)
        {
            if (Job.IsOpen) ed.WriteMessage($"\nJob {Job.ProjectId} closed; the drawing stays as it is.");
            Job.Close();
            JobView.Report(ed);
            return;
        }
        if (!int.TryParse(typed, out int projectId))
        {
            ed.WriteMessage("\nNot a job number.");
            return;
        }

        // Loading replaces the drawing, so a drawing with work in it is
        // attached unless the person says otherwise.
        bool drawn = Prompts.WithoutDecoration(doc.Database, Prompts.AllOfModelspace(doc.Database)).Length > 0;
        ed.WriteMessage("\n  Load   - lay the job's drawing in" + (drawn ? ", in place of this one" : "")
                        + "; runs are kept on the job's history"
                        + "\n  Attach - keep your drawing; the job answers runs and keeps a log line of each"
                        + "\n  Data   - keep your drawing; the job only answers runs, nothing is written to it");
        string? how = Prompts.AskKeyword(ed, $"Open job {projectId}", drawn ? "Attach" : "Load",
                                         "Load", "Attach", "Data");
        if (how == null) return;

        try
        {
            if (how == "Load")
            {
                OperationResultDTO laid = await OperationService.ProjectDrawing(projectId);
                if (!string.IsNullOrEmpty(laid.Error)) { ed.WriteMessage($"\n{laid.Message ?? laid.Error}"); return; }
                Job.Open(projectId, JobMode.Loaded);
                JobView.LayIn(doc, laid, fresh: true);
            }
            else
            {
                await OperationService.ProjectExists(projectId);
                Job.Open(projectId, how == "Data" ? JobMode.Data : JobMode.Attached);
            }
        }
        catch (System.Net.Http.HttpRequestException ex)
            when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            ed.WriteMessage($"\nThere is no job {projectId}.");
            return;
        }
        catch (Exception ex)
        {
            ed.WriteMessage($"\nError: {ex.Message}");
            return;
        }
        JobView.Report(ed);
    }

    /// <summary>
    /// Start a job's operation work over: every run of it, with its drawings
    /// and notes, deleted on the server, and the pictures of its states here.
    /// For development, when a job is left where nothing can go on from it.
    ///
    /// The states laid in have to go too: the server reuses the ids of deleted
    /// drawings, and a state laid in is known by its id and trusted never to
    /// go stale.
    /// The drawing itself is left as it is.
    /// </summary>
    [CommandMethod("ADRESET")]
    public async void Reset()
    {
        Document doc = Application.DocumentManager.MdiActiveDocument;
        Editor ed = doc.Editor;
        Database db = doc.Database;
        if (!Prompts.LoggedIn(ed)) return;

        int? open = Job.ProjectId;
        PromptResult said = ed.GetString(new PromptStringOptions(
            "\nJob to reset" + (open.HasValue ? $" <{open.Value}>" : "") + ": ") { AllowSpaces = false });
        if (said.Status != PromptStatus.OK) return;
        string typed = said.StringResult.Trim();
        int projectId;
        if (typed.Length == 0 && open.HasValue) projectId = open.Value;
        else if (!int.TryParse(typed, out projectId))
        {
            ed.WriteMessage("\nNot a job number.");
            return;
        }

        string? sure = Prompts.AskKeyword(ed, $"Delete ALL operation runs of job {projectId} - every "
                                              + "drawing, branch and note? This cannot be undone",
                                          "No", "Yes", "No");
        if (sure != "Yes")
        {
            ed.WriteMessage("\nCancelled.");
            return;
        }

        try
        {
            ResetDTO reset = await OperationService.Reset(projectId);
            if (!string.IsNullOrEmpty(reset.Error))
            {
                ed.WriteMessage($"\nReset refused: {reset.Message ?? reset.Error}");
                return;
            }
            ed.WriteMessage($"\nJob {projectId} reset: {reset.RunsDeleted} runs, "
                            + $"{reset.ArtifactsDeleted} drawings and {reset.NotesDeleted} notes deleted.");
        }
        catch (Exception ex)
        {
            ed.WriteMessage($"\nError: {ex.Message}");
            return;
        }

        if (Job.Paused?.ProjectId == projectId) Job.Paused = null;
        // The states kept whole go for the same reason the ones laid in do: ids are reused.
        DrawingCache.Forget(projectId);
        // The states laid in carry no job, so they go whenever this drawing
        // may be holding this job: it is the one open, or none is.
        if (open == null || open == projectId)
        {
            int pictures;
            using (doc.LockDocument())
            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                // The states laid in beside one another, then pictures made as blocks.
                OperationGridService.Clear(tr, db);
                pictures = GridService.ForgetPictures(tr, db);
                tr.Commit();
            }
            if (pictures > 0) ed.WriteMessage($"\nRemoved {pictures} pictures of earlier states.");
        }
        if (open == projectId)
        {
            Job.Close();
            ed.WriteMessage($"\nJob {projectId} closed; ADOPEN it to start again.");
        }
        JobView.Report(ed);
    }

    /// <summary>Who is logged in, the job and where it stands, and the options in force.</summary>
    [CommandMethod("ADSTATUS")]
    public void Status()
    {
        Editor ed = Application.DocumentManager.MdiActiveDocument.Editor;
        PluginSettings settings = PluginSettings.Current;
        ed.WriteMessage(autodraw.Auth.IsLoggedIn
            ? $"\nLogged in as {autodraw.Auth.CurrentUser} ({autodraw.Auth.Role})."
            : "\nNot logged in (ADLOGIN).");
        ed.WriteMessage(Job.Mode switch
        {
            JobMode.Loaded => "\nThe job's drawing is laid in: runs are kept on its history.",
            JobMode.Attached => "\nThe drawing is yours: runs work on what you select, the job answers and keeps the log.",
            JobMode.Data => "\nThe drawing is yours: runs work on what you select and the job only answers; nothing is written to it.",
            _ => "\nNo job: runs work on what you select and ask everything.",
        });
        ed.WriteMessage($"\nOptions: recipes stop {(settings.StepThrough ? "after every operation" : "at reviews")}, "
                        + $"layout {Options.LayoutOf(settings)} {settings.Direction}, "
                        + $"depth {(settings.StepsDepth == 0 ? "off" : settings.StepsDepth < 0 ? "all" : settings.StepsDepth.ToString())}.");
        if (Job.Last != null) ed.WriteMessage($"\nLast run: {Job.Last.Name} (ADRUN Enter to run it again).");
        JobView.Report(ed);
    }

    [CommandMethod("ADBACK")]
    public async void Back()
    {
        Document doc = Application.DocumentManager.MdiActiveDocument;
        Editor ed = doc.Editor;
        if (!Job.IsLoaded)
        {
            ed.WriteMessage("\nNo job loaded: ADOPEN a job and Load it to move along its history.");
            return;
        }
        try
        {
            int projectId = Job.ProjectId!.Value;
            // Enter for one operation; else a number from ADLOG or an
            // operation's name, its newest run before the drawing now.
            PromptResult asked = ed.GetString(new PromptStringOptions(
                "\nBack to (ADLOG number or operation name), or Enter for one operation: ")
            { AllowSpaces = false });
            if (asked.Status != PromptStatus.OK) return;
            string typed = asked.StringResult.Trim();
            int? to = typed.Length > 0 ? await LogEntry(projectId, typed, ed) : JobView.OneBack();
            if (typed.Length > 0 && to == null) return;

            // Laid in from what is kept first, and only then is the server
            // told; with something needed not kept, the server is asked first.
            int? from = Job.CurrentArtifact;
            OperationResultDTO? kept = to.HasValue ? JobView.FromCache(to.Value) : null;
            if (kept == null)
            {
                await Moved(doc, await OperationService.Step(projectId, false, to));
                return;
            }
            TempTiming.Start();
            JobView.LayIn(doc, kept);
            OperationResultDTO moved = await OperationService.Step(projectId, false, to, from, timed: false);
            if (!string.IsNullOrEmpty(moved.Error))
            {
                // Moved on elsewhere, or refused: lay the job in where it is.
                ed.WriteMessage($"\n{moved.Message ?? moved.Error} Laying the job in where it is.");
                await Moved(doc, await OperationService.ProjectDrawing(projectId));
                return;
            }
            // What was laid in from the cache is what the server has: only
            // what it says of the job is taken. Otherwise its reply is laid in.
            if (moved.ArtifactId == to && moved.DrawingHeld && (moved.States ?? new()).All(state => state.Held))
                JobView.Adopt(moved);
            else
                JobView.LayIn(doc, moved);
        }
        catch (Exception ex)
        {
            ed.WriteMessage($"\nError: {ex.Message}");
        }
        finally
        {
            JobView.Report(ed);
        }
    }

    /// <summary>
    /// Forward along the loaded job's history. The ways on are asked first -
    /// metadata only - and where there are several, which one; where the way
    /// chosen runs on further, one operation or to its end. Only then is it
    /// laid in, the states not kept downloaded.
    /// </summary>
    [CommandMethod("ADFORWARD")]
    public async void Forward()
    {
        Document doc = Application.DocumentManager.MdiActiveDocument;
        Editor ed = doc.Editor;
        if (!Job.IsLoaded)
        {
            ed.WriteMessage("\nNo job loaded: ADOPEN a job and Load it to move along its history.");
            return;
        }
        try
        {
            int projectId = Job.ProjectId!.Value;
            OperationResultDTO next = await OperationService.Next(projectId);
            if (!string.IsNullOrEmpty(next.Error)) { ed.WriteMessage($"\n{next.Message ?? next.Error}"); return; }
            if (next.ArtifactId != Job.CurrentArtifact)
            {
                ed.WriteMessage($"\nJob {projectId} has moved on elsewhere: ADOPEN it and Load it to see where it is.");
                return;
            }
            List<WayOnDTO> ways = next.WaysOn ?? new List<WayOnDTO>();
            Job.WaysOn = ways;
            if (ways.Count == 0)
            {
                ed.WriteMessage("\nNothing further: this is the newest drawing on its branch.");
                return;
            }

            WayOnDTO chosen = ways[0];
            if (ways.Count > 1)
            {
                ed.WriteMessage($"\n{ways.Count} ways on from here, newest first:");
                for (int i = 0; i < ways.Count; i++)
                    ed.WriteMessage($"\n  {i + 1}. {WayOn(ways[i])}");
                var which = new PromptIntegerOptions($"\nWhich way on (1 to {ways.Count})")
                {
                    AllowNone = true,
                    AllowNegative = false,
                    AllowZero = false,
                    LowerLimit = 1,
                    UpperLimit = ways.Count,
                    DefaultValue = 1,
                    UseDefaultValue = true,
                };
                PromptIntegerResult said = ed.GetInteger(which);
                if (said.Status != PromptStatus.OK) return;
                chosen = ways[said.Value - 1];
            }

            int to = chosen.ArtifactId;
            if (chosen.Ahead > 1)
            {
                string? how = Prompts.AskKeyword(ed,
                    $"One operation on, or to the end of that branch ({chosen.Ahead} on, at {Bare(chosen.TipOperation)})",
                    "Step", "Step", "End");
                if (how == null) return;
                if (how == "End") to = chosen.TipArtifactId;
            }
            await Moved(doc, await OperationService.Step(projectId, true, to, Job.CurrentArtifact));
        }
        catch (Exception ex)
        {
            ed.WriteMessage($"\nError: {ex.Message}");
        }
        finally
        {
            JobView.Report(ed);
        }
    }

    /// <summary>A reply moving the job laid in, or what refused it said.</summary>
    private static Task Moved(Document doc, OperationResultDTO moved)
    {
        if (!string.IsNullOrEmpty(moved.Error)) doc.Editor.WriteMessage($"\n{moved.Message ?? moved.Error}");
        if (moved.Drawing != null || moved.DrawingHeld) JobView.LayIn(doc, moved);
        return Task.CompletedTask;
    }

    /// <summary>One way on, as it is listed to choose from.</summary>
    private static string WayOn(WayOnDTO way)
    {
        string what = way.Source == "submitted" ? "changed in CAD" : Bare(way.Operation);
        string recipe = way.Recipe != null ? $" ({way.Recipe})" : "";
        string ahead = way.Ahead > 1 ? $", {way.Ahead} operations on to {Bare(way.TipOperation)}" : "";
        return $"{what}{recipe}{Prompts.When(way.CreatedAt)}{ahead}";
    }

    private static string Bare(string? operation) => (operation ?? "?").Split('@')[0];

    /// <summary>
    /// The drawing an ADLOG entry stands for: by its number as ADLOG prints it,
    /// or the newest run of an operation by name - before the drawing now.
    /// Null, having said why, where there is none.
    /// </summary>
    private static async Task<int?> LogEntry(int projectId, string typed, Editor ed)
    {
        RunLogDTO log = await OperationService.Log(projectId);
        if (!string.IsNullOrEmpty(log.Error)) { ed.WriteMessage($"\n{log.Message ?? log.Error}"); return null; }
        // Numbered as ADLOG numbers them: every entry but the notes before anything.
        List<RunLogEntryDTO> numbered = log.Log
            .Where(entry => entry.ArtifactId != null || entry.Operation != null).ToList();
        if (int.TryParse(typed, out int number))
        {
            if (number < 1 || number >= numbered.Count)
            {
                ed.WriteMessage($"\nNo earlier entry {number}: ADLOG lists 1 to {numbered.Count}, the last being where the job is now.");
                return null;
            }
            return numbered[number - 1].ArtifactId;
        }
        string name = typed.Split('@')[0];
        for (int i = numbered.Count - 2; i >= 0; i--)
            if (string.Equals(numbered[i].Operation?.Split('@')[0], name, StringComparison.OrdinalIgnoreCase))
            {
                ed.WriteMessage($"\nBack to {i + 1}. {numbered[i].Operation} (ADLOG).");
                return numbered[i].ArtifactId;
            }
        ed.WriteMessage($"\nNo {name} earlier on the job's history (ADLOG).");
        return null;
    }

    /// <summary>
    /// Write a note in the job's log, beside what the runs said: for one item
    /// or the whole job, against the drawing the job is at.
    /// </summary>
    [CommandMethod("ADNOTE")]
    public async void Note()
    {
        Editor ed = Application.DocumentManager.MdiActiveDocument.Editor;
        if (!Prompts.LoggedIn(ed)) return;
        if (!Job.Writable)
        {
            ed.WriteMessage(Job.Mode == JobMode.Data
                ? $"\nJob {Job.ProjectId} is open for its data only: ADOPEN it and Attach or Load to write in its log."
                : "\nNo job open (ADOPEN): a note goes in a job's log.");
            return;
        }
        PromptResult typed = ed.GetString(new PromptStringOptions("\nNote: ") { AllowSpaces = true });
        if (typed.Status != PromptStatus.OK || string.IsNullOrWhiteSpace(typed.StringResult)) return;

        // The items the history has drawn are offered; any item's id is taken.
        List<int> items = Job.Items;
        var which = new PromptIntegerOptions(items.Count > 0
            ? $"\nFor item ({string.Join(", ", items)}), or Enter for the whole job: "
            : "\nFor item id, or Enter for the whole job: ")
        {
            AllowNone = true,
            AllowNegative = false,
            AllowZero = false,
        };
        PromptIntegerResult item = ed.GetInteger(which);
        if (item.Status != PromptStatus.OK && item.Status != PromptStatus.None) return;
        int? itemId = item.Status == PromptStatus.OK ? item.Value : null;

        try
        {
            RunLogDTO log = await OperationService.AddNote(Job.ProjectId!.Value, typed.StringResult.Trim(), itemId);
            if (!string.IsNullOrEmpty(log.Error)) { ed.WriteMessage($"\nNot written: {log.Message ?? log.Error}"); return; }
            ed.WriteMessage(itemId.HasValue ? $"\nNoted for item {itemId}." : "\nNoted for the job.");
        }
        catch (Exception ex)
        {
            ed.WriteMessage($"\nError: {ex.Message}");
        }
    }

    /// <summary>
    /// The job's log: each operation along its history, oldest first, with
    /// what it said when it ran and what people wrote.
    /// </summary>
    [CommandMethod("ADLOG")]
    public async void Log()
    {
        Editor ed = Application.DocumentManager.MdiActiveDocument.Editor;
        if (!Prompts.LoggedIn(ed)) return;
        // Reading the log makes the job a run if it has none: not for a job
        // open for its data only.
        if (!Job.Writable)
        {
            ed.WriteMessage(Job.Mode == JobMode.Data
                ? $"\nJob {Job.ProjectId} is open for its data only: ADOPEN it and Attach or Load to see its log."
                : "\nNo job open (ADOPEN).");
            return;
        }
        try
        {
            RunLogDTO log = await OperationService.Log(Job.ProjectId!.Value);
            if (!string.IsNullOrEmpty(log.Error)) { ed.WriteMessage($"\n{log.Message ?? log.Error}"); return; }
            if (log.Log.Count == 0) { ed.WriteMessage("\nNothing in the log yet."); return; }
            ed.WriteMessage($"\nJob {Job.ProjectId}'s log:");
            int number = 0;
            foreach (RunLogEntryDTO entry in log.Log)
            {
                if (entry.ArtifactId == null && entry.Operation == null)
                    ed.WriteMessage("\n  Notes:");
                else
                {
                    number++;
                    string what = entry.Operation ?? (entry.Source == "submitted" ? "changed in CAD" : entry.Source ?? "?");
                    string recipe = entry.Recipe != null ? $" ({entry.Recipe})" : "";
                    string items = entry.Items is { Count: > 0 } ? $", items {string.Join(", ", entry.Items)}" : "";
                    ed.WriteMessage($"\n  {number}. {what}{recipe}{items}{Prompts.When(entry.CreatedAt)}");
                }
                if (!string.IsNullOrWhiteSpace(entry.Notes))
                    foreach (string line in entry.Notes.Split('\n'))
                        ed.WriteMessage("\n       " + line.TrimEnd());
                foreach (RunNoteDTO note in entry.Written ?? new List<RunNoteDTO>())
                {
                    string forItem = note.ItemId.HasValue ? $" on item {note.ItemId}" : "";
                    ed.WriteMessage($"\n       > {note.User ?? "someone"}{forItem}{Prompts.When(note.CreatedAt)}: {note.Text}");
                }
            }
        }
        catch (Exception ex)
        {
            ed.WriteMessage($"\nError: {ex.Message}");
        }
    }
}

/// <summary>ADOPTIONS: how every run goes and how a job's drawing is laid out.</summary>
public class Options
{
    /// <summary>
    /// Pause: a recipe stops after every operation (Each) or only at a step
    /// marked for review (Reviews). Layout: each state drawn over the last
    /// (Replace), kept beside it (Stack), or a loaded job's history as a grid
    /// of operations by items (Grid). Direction: which way states run. Depth:
    /// how far into a free run of several steps its states are drawn, in Stack.
    /// </summary>
    [CommandMethod("ADOPTIONS")]
    public void Change()
    {
        Editor ed = Application.DocumentManager.MdiActiveDocument.Editor;
        PluginSettings settings = PluginSettings.Current;
        string laidOutAs = LayoutOf(settings) + "/" + settings.Direction;

        while (true)
        {
            string depth = settings.StepsDepth == 0 ? "Off" : settings.StepsDepth < 0 ? "All" : settings.StepsDepth.ToString();
            string history = settings.HistoryDepth <= 0 ? "All" : settings.HistoryDepth.ToString();
            var options = new PromptKeywordOptions(
                $"\nPause {(settings.StepThrough ? "Each" : "Reviews")}, layout {LayoutOf(settings)}, "
                + $"direction {settings.Direction}, depth {depth}, history {history}, timing {(settings.Timing ? "On" : "Off")}. "
                + "Change [Pause/Layout/Direction/Depth/History/Timing] <done>: ");
            options.Keywords.Add("Pause");
            options.Keywords.Add("Layout");
            options.Keywords.Add("Direction");
            options.Keywords.Add("Depth");
            options.Keywords.Add("History");
            options.Keywords.Add("Timing");
            options.AllowNone = true;
            PromptResult picked = ed.GetKeywords(options);
            if (picked.Status != PromptStatus.OK || string.IsNullOrEmpty(picked.StringResult)) break;

            switch (picked.StringResult)
            {
                case "Pause":
                {
                    string? said = Prompts.AskKeyword(ed,
                        "A recipe stops after each operation, or only at reviews",
                        settings.StepThrough ? "Each" : "Reviews", "Each", "Reviews");
                    if (said == null) continue;
                    settings.StepThrough = said == "Each";
                    break;
                }
                case "Layout":
                {
                    string? said = Prompts.AskKeyword(ed,
                        "Each state replaces the last, stacks beside it, or a job's history as a grid of operations by items",
                        LayoutOf(settings), "Replace", "Stack", "Grid");
                    if (said == null) continue;
                    // Grid is for a job's history only; free runs keep Replace or Stack.
                    settings.OperationsGrid = said == "Grid";
                    if (!settings.OperationsGrid) settings.Layout = said;
                    break;
                }
                case "Direction":
                {
                    string? said = Prompts.AskKeyword(ed, "States run", settings.Direction, "Right", "Down");
                    if (said == null) continue;
                    settings.Direction = said;
                    break;
                }
                case "History":
                {
                    var asked = new PromptIntegerOptions(
                        "\nIn Stack, draw only the newest this many operations of a loaded job (0 for all)")
                    {
                        AllowNegative = false,
                        AllowNone = true,
                        DefaultValue = Math.Max(settings.HistoryDepth, 0),
                        UseDefaultValue = true,
                    };
                    PromptIntegerResult said = ed.GetInteger(asked);
                    if (said.Status != PromptStatus.OK) continue;
                    settings.HistoryDepth = said.Value;
                    break;
                }
                case "Timing":
                {
                    string? said = Prompts.AskKeyword(ed, "Write where the time went after every lay-in of a job",
                                                      settings.Timing ? "On" : "Off", "On", "Off");
                    if (said == null) continue;
                    settings.Timing = said == "On";
                    break;
                }
                default:
                {
                    var asked = new PromptIntegerOptions(
                        "\nIn Stack, draw each state of a free run of several steps down to depth (0 off, 1 each step, 2 into its recipes) or [All]")
                    {
                        AllowNegative = false,
                        AllowNone = true,
                        DefaultValue = Math.Max(settings.StepsDepth, 0),
                        UseDefaultValue = settings.StepsDepth >= 0,
                    };
                    asked.Keywords.Add("All");
                    PromptIntegerResult said = ed.GetInteger(asked);
                    if (said.Status == PromptStatus.Keyword) settings.StepsDepth = -1;
                    else if (said.Status == PromptStatus.OK) settings.StepsDepth = said.Value;
                    else continue;
                    break;
                }
            }
            settings.Save();
        }

        // A loaded job is laid out as asked for when it is laid in, so a change
        // is seen by laying it in again - not done here, as that would drop
        // anything changed by hand and not yet sent.
        if (LayoutOf(settings) + "/" + settings.Direction != laidOutAs && Job.IsLoaded)
            ed.WriteMessage($"\nADOPEN {Job.ProjectId} and Load it to see it laid out as set.");
    }

    public static string LayoutOf(PluginSettings settings) =>
        settings.OperationsGrid ? "Grid" : settings.Layout;
}
