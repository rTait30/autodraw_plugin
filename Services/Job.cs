using System.Collections.Generic;
using Autodesk.AutoCAD.Geometry;
using Newtonsoft.Json.Linq;
using autodraw_plugin.Models.Operations;

namespace autodraw_plugin.Services;

/// <summary>How the open job relates to the drawing on screen.</summary>
public enum JobMode
{
    /// <summary>No job: ADRUN works on what is selected, answers asked.</summary>
    None,

    /// <summary>
    /// The job's own drawing is laid in, and runs are kept on its history -
    /// a job the server draws. ADBACK, ADFORWARD and ADCONTINUE work along it.
    /// </summary>
    Loaded,

    /// <summary>
    /// The drawing is the person's own; the job only answers what runs ask
    /// (its fabric, its quantities) and takes the log. ADRUN works on the
    /// selection and nothing of the drawing is replaced or recorded.
    /// </summary>
    Attached,

    /// <summary>
    /// As Attached, but nothing is ever written to the job: it only answers
    /// what runs ask - its fabric, its quantities. No log line, no notes.
    /// </summary>
    Data,
}

/// <summary>
/// The job open in this AutoCAD: everything the commands act on, in one place.
///
/// None of it is the plugin's own: each field is what the server last said,
/// and opening the job again (ADOPEN) fills it afresh - the waiting point
/// included, which the server keeps on the run. So nothing is lost when
/// AutoCAD closes, and two machines see the same job.
/// </summary>
public static class Job
{
    public static int? ProjectId { get; private set; }

    public static JobMode Mode { get; private set; } = JobMode.None;

    public static bool IsLoaded => Mode == JobMode.Loaded && ProjectId.HasValue;

    public static bool IsOpen => Mode != JobMode.None && ProjectId.HasValue;

    /// <summary>The project a free run takes its answers from: the attached job's, or the one data comes from.</summary>
    public static int? AnswersFrom => Mode is JobMode.Attached or JobMode.Data ? ProjectId : null;

    /// <summary>Whether the job may be written to - its log, its notes. Not when it only gives data.</summary>
    public static bool Writable => IsOpen && Mode != JobMode.Data;

    /// <summary>The job's drawing last laid in, which the next run starts from.</summary>
    public static int? CurrentArtifact { get; set; }

    /// <summary>The operation the laid-in drawing was made by, for the status line.</summary>
    public static string? At { get; set; }

    /// <summary>
    /// How far the laid-in drawing was moved from where the server made it, item
    /// by item, to sit after its history in lanes (Layout Stack,
    /// OperationGridService.Lay). Every export moves each entity back by its
    /// lane's move, so the server only ever sees the drawing where it made it.
    /// </summary>
    public static OperationGridService.Placement Shift { get; set; } = OperationGridService.Placement.None;

    /// <summary>
    /// The run stopped for a person, which ADCONTINUE goes on with; null when none
    /// is. A free run's stop lives only here, since the server keeps nothing
    /// of a free run; a job's comes back from the server whenever it is laid in.
    /// </summary>
    public static PausedRun? Paused { get; set; }

    /// <summary>
    /// With nothing waiting: the recipe whose step made the drawing laid in,
    /// from the step after it (`goes_on`) - what ADCONTINUE offers to go on
    /// with from here, as a new branch where the drawing has ways on already.
    /// </summary>
    public static PausedRun? GoesOn { get; set; }

    /// <summary>
    /// The history of the drawing last laid in, oldest first (`history_notes`),
    /// and its states as the server listed them, without their drawings - what
    /// ADBACK lays in from the cache before asking the server.
    /// </summary>
    public static List<JObject> History { get; set; } = new();

    public static List<OperationStateDTO> States { get; set; } = new();

    /// <summary>The ways on from the drawing last laid in, newest first.</summary>
    public static List<WayOnDTO> WaysOn { get; set; } = new();

    /// <summary>The job items its history has drawn, offered when a note is for one.</summary>
    public static List<int> Items { get; set; } = new();

    /// <summary>The last run, with the answers it was given, for ADRUN Again.</summary>
    public static LastRun? Last { get; set; }

    /// <summary>
    /// The items the run under way leaves out - Enter at an item's selection -
    /// numbered from 0 as the server numbers them; null for none. Sent with
    /// every request of the run as `skip_items`, so a stop keeps them for ADCONTINUE.
    /// </summary>
    public static List<int>? RunSkip { get; set; }

    public static void Open(int projectId, JobMode mode)
    {
        Close();
        ProjectId = projectId;
        Mode = mode;
    }

    public static void Close()
    {
        ProjectId = null;
        Mode = JobMode.None;
        CurrentArtifact = null;
        At = null;
        Shift = OperationGridService.Placement.None;
        Items = new List<int>();
        History = new List<JObject>();
        States = new List<OperationStateDTO>();
        WaysOn = new List<WayOnDTO>();
        GoesOn = null;
        // A free run waiting stays: it is not the job's.
        if (Paused?.ProjectId != null) Paused = null;
    }

    /// <summary>The project's drawing was taken away from under the job (ADSTEPRESET).</summary>
    public static void Forget(int projectId)
    {
        if (ProjectId != projectId) return;
        CurrentArtifact = null;
        At = null;
        Shift = OperationGridService.Placement.None;
        if (Mode == JobMode.Loaded) Mode = JobMode.Attached;
        GoesOn = null;
        if (Paused?.ProjectId == projectId) Paused = null;
    }

    /// <summary>One line saying where things stand and what to do next.</summary>
    public static string Status()
    {
        string job = Mode switch
        {
            JobMode.Loaded => $"Job {ProjectId}" + (At != null ? $" at {At}" : ", nothing drawn yet")
                              + (WaysOn.Count > 1 ? $", {WaysOn.Count} ways on from here (ADFORWARD)" : ""),
            JobMode.Attached => $"Job {ProjectId} attached to your drawing",
            JobMode.Data => $"Answers from job {ProjectId}, nothing written to it - ADRUN works on what you select",
            _ => "No job open - ADRUN works on what you select",
        };
        if (Paused == null && GoesOn != null && IsLoaded)
            return $"{job}. ADCONTINUE to go on with {GoesOn.Name} from step {GoesOn.Next} of {GoesOn.Steps}"
                   + (WaysOn.Count > 0 ? " as a new branch." : ".");
        if (Paused == null) return job + ".";
        string next = Paused.ProjectId.HasValue && !IsLoaded
            ? $"ADOPEN {Paused.ProjectId} to go on with it"
            : "ADCONTINUE to go on";
        return $"{job}. {Paused.Name} waits at step {Paused.Next}: {next}.";
    }
}

/// <summary>A run stopped for a person, as ADCONTINUE sends it on.</summary>
public class PausedRun
{
    /// <summary>The job it ran on, or null for a free run.</summary>
    public int? ProjectId { get; init; }
    public string Name { get; init; } = "";
    public JObject Inputs { get; init; } = new();
    public int Next { get; init; }
    public int Step { get; init; }
    public int Steps { get; init; }
    public string? Message { get; init; }
    /// <summary>What a free run had settled, sent back going on; a job's run keeps its own.</summary>
    public JToken? Facts { get; init; }
}

/// <summary>What ADRUN last ran, to run again as it was.</summary>
public class LastRun
{
    public string Name { get; init; } = "";
    public JObject Inputs { get; init; } = new();
    public int Start { get; init; } = 1;
}
