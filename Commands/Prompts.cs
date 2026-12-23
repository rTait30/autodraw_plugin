using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Newtonsoft.Json.Linq;
using autodraw_plugin.Models.Operations;
using autodraw_plugin.Services;

namespace autodraw_plugin.Commands;

/// <summary>
/// Asking the designer, and choosing what to send: the prompts every command
/// shares. What a value means is the operation's business - it says what it
/// needs and of what type, and this only picks the prompt to ask it with.
/// </summary>
internal static class Prompts
{
    public static bool LoggedIn(Editor ed)
    {
        if (autodraw.Auth.IsLoggedIn) return true;
        ed.WriteMessage("\nPlease login first (ADLOGIN).");
        return false;
    }

    /// <summary>What to run: a name or names, from which step, with which answers already given.</summary>
    public record Choice(string Name, int Start, JObject Inputs);

    /// <summary>
    /// An operation or recipe by name - the start of one is enough where no
    /// other starts the same way - or by its number in the list (`List`), or
    /// several names separated by commas, run in turn as a recipe saved
    /// nowhere, each with answers in brackets where it is given any. `Again`
    /// is the last run with the answers it was given; `Part` a recipe from a
    /// step picked. Asked before anything is fetched: the list is the
    /// server's, kept for the session, and wanted only for a number, Part or
    /// a short name. Null when cancelled.
    /// </summary>
    public static async Task<Choice?> ChooseOperation(Editor ed)
    {
        string again = Job.Last != null ? $" <{Job.Last.Name}>" : "";
        while (true)
        {
            PromptResult said = ed.GetString(new PromptStringOptions(
                $"\nName, number, or [Again/Part/List]{again}: ") { AllowSpaces = true });
            if (said.Status != PromptStatus.OK) return null;
            string typed = said.StringResult.Trim();

            // Enter, or Again: the last run as it was, answers and all.
            if (typed.Length == 0 || Is(typed, "a", "again"))
            {
                if (Job.Last == null) { ed.WriteMessage("\nNothing has been run yet."); return null; }
                return new Choice(Job.Last.Name, Job.Last.Start, (JObject)Job.Last.Inputs.DeepClone());
            }
            if (Is(typed, "p", "part"))
                return ChoosePart(ed, await OperationService.Catalogue());
            if (Is(typed, "l", "list", "?"))
            {
                // Fetched afresh: how to pick up an operation or recipe added
                // since the list was kept.
                List<OperationDTO> all = (await OperationService.Catalogue(fresh: true)).Operations;
                if (all.Count == 0) { ed.WriteMessage("\nThe server offers no operations."); return null; }
                for (int i = 0; i < all.Count; i++)
                    ed.WriteMessage($"\n  {i + 1}. {all[i].Id}" + (all[i].Kind == "recipe" ? "  (recipe)" : ""));
                continue;
            }
            if (int.TryParse(typed, out int number))
            {
                List<OperationDTO> listed = (await OperationService.Catalogue()).Operations;
                if (number < 1 || number > listed.Count) { ed.WriteMessage("\nNo such number."); return null; }
                return new Choice(listed[number - 1].Name, 1, new JObject());
            }
            string? named = await Named(ed, typed);
            if (named != null) return new Choice(named, 1, new JObject());
            // A short name that fits several: they were listed, asked again.
        }
    }

    private static bool Is(string typed, params string[] words) =>
        words.Any(word => typed.Equals(word, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The line typed, each step's name written out in full where only its
    /// start was typed and no other name starts that way. A name not on the
    /// list kept is looked for on the server's list afresh, and failing that
    /// goes as typed, for the server to say what it makes of it. Null where a
    /// start fits several, which are listed.
    /// </summary>
    private static async Task<string?> Named(Editor ed, string typed)
    {
        List<string> steps = TopLevelSteps(typed);
        var written = new List<string>();
        bool fetched = false;
        foreach (string step in steps)
        {
            int open = step.IndexOf('(');
            string name = (open < 0 ? step : step.Substring(0, open)).Trim();
            string rest = open < 0 ? "" : step.Substring(open);
            if (name.Contains('@')) { written.Add(step.Trim()); continue; }

            List<string> fits = Fits(await OperationService.Catalogue(), name);
            if (fits.Count == 0 && !fetched)
            {
                fetched = true;
                fits = Fits(await OperationService.Catalogue(fresh: true), name);
            }
            if (fits.Count > 1)
            {
                ed.WriteMessage($"\n{name} could be {string.Join(", ", fits)}.");
                return null;
            }
            written.Add((fits.Count == 1 ? fits[0] : name) + rest);
        }
        return string.Join(", ", written);
    }

    /// <summary>The names `name` is: itself where it is one, else every name it starts.</summary>
    private static List<string> Fits(OperationCatalogueDTO catalogue, string name)
    {
        List<string> names = catalogue.Operations.Select(o => o.Name).Distinct().ToList();
        string? exact = names.FirstOrDefault(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (exact != null) return new List<string> { exact };
        return names.Where(n => n.StartsWith(name, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>A line cut at its commas, but not those inside a step's brackets.</summary>
    private static List<string> TopLevelSteps(string line)
    {
        var steps = new List<string>();
        int depth = 0, from = 0;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}') depth = Math.Max(0, depth - 1);
            else if (c == ',' && depth == 0)
            {
                steps.Add(line.Substring(from, i - from));
                from = i + 1;
            }
        }
        steps.Add(line.Substring(from));
        return steps.Where(s => s.Trim().Length > 0).ToList();
    }

    /// <summary>A recipe from the recipes alone, then the step to start at from its operations as they run.</summary>
    private static Choice? ChoosePart(Editor ed, OperationCatalogueDTO catalogue)
    {
        List<OperationDTO> recipes = catalogue.Operations
            .Where(o => o.Kind == "recipe" && o.Broken == null && o.Operations.Count > 0)
            .ToList();
        if (recipes.Count == 0) { ed.WriteMessage("\nThe server has no recipes."); return null; }
        for (int i = 0; i < recipes.Count; i++)
            ed.WriteMessage($"\n  {i + 1}. {recipes[i].Id}");
        int? which = PickNumber(ed, "\nWhich recipe: ", recipes.Count, null);
        if (which == null) return null;
        OperationDTO recipe = recipes[which.Value - 1];

        for (int i = 0; i < recipe.Operations.Count; i++)
            ed.WriteMessage($"\n  {i + 1}. {recipe.Operations[i]}");
        int? start = PickNumber(ed, "\nStart at step: ", recipe.Operations.Count, null);
        return start == null ? null : new Choice(recipe.Name, start.Value, new JObject());
    }

    /// <summary>Which step of a recipe is asking or refused, where there are several.</summary>
    public static void SayStep(Editor ed, OperationResultDTO result)
    {
        if (result.Step.HasValue && result.Steps > 1)
            ed.WriteMessage($"\nStep {result.Step} of {result.Steps}, {result.Operation}:");
    }

    public static void SayRan(Editor ed, OperationResultDTO result)
    {
        if (result.Ran != null && result.Ran.Count > 1)
            ed.WriteMessage($"\nRan {string.Join(", ", result.Ran)}.");
    }

    /// <summary>What a run said: its notes and warnings, as they are kept in the job's log.</summary>
    public static void SayNotes(Editor ed, OperationResultDTO result)
    {
        if (!string.IsNullOrWhiteSpace(result.Notes)) ed.WriteMessage("\n" + result.Notes);
        foreach (string warning in result.Warnings ?? new List<string>())
            ed.WriteMessage("\nWarning: " + warning);
    }

    public static int? PickNumber(Editor ed, string message, int count, int? byDefault)
    {
        PromptIntegerOptions options = new PromptIntegerOptions(message)
        {
            LowerLimit = 1,
            UpperLimit = count,
        };
        if (byDefault.HasValue) { options.DefaultValue = byDefault.Value; options.UseDefaultValue = true; }
        PromptIntegerResult picked = ed.GetInteger(options);
        return picked.Status == PromptStatus.OK ? picked.Value : null;
    }

    /// <summary>A line of text, Enter to keep what is there; null when cancelled.</summary>
    public static string? AskText(Editor ed, string what, string? now)
    {
        PromptResult said = ed.GetString(new PromptStringOptions(string.IsNullOrEmpty(now)
            ? $"\n{what} (Enter for none): "
            : $"\n{what} <{now}> (Enter to keep): ") { AllowSpaces = true });
        return said.Status == PromptStatus.OK ? said.StringResult.Trim() : null;
    }

    /// <summary>One of a few words, the one in force by default; null when cancelled.</summary>
    /// <remarks>
    /// The question is plain words, no brackets: AutoCAD writes the choices
    /// after it as it always does - `Open job 124 [Load/Attach/Data] &lt;Load&gt;:` -
    /// and a question with brackets of its own reads as a broken prompt.
    /// </remarks>
    public static string? AskKeyword(Editor ed, string question, string now, params string[] words)
    {
        var options = new PromptKeywordOptions("\n" + question.TrimStart('\n')) { AppendKeywordsToMessage = true };
        foreach (string word in words) options.Keywords.Add(word);
        options.Keywords.Default = now;
        PromptResult said = ed.GetKeywords(options);
        return said.Status == PromptStatus.OK ? said.StringResult : null;
    }

    /// <summary>
    /// What to send: a selection, or Enter for the whole drawing. Never the
    /// decoration layers, which the server must not adopt as geometry.
    /// Null when cancelled.
    /// </summary>
    public static ObjectId[]? SelectToSend(Editor ed, Database db)
    {
        PromptSelectionOptions options = new PromptSelectionOptions
        {
            MessageForAdding = "\nSelect what to send, or Enter for the whole drawing: ",
        };
        PromptSelectionResult picked = ed.GetSelection(options);

        IEnumerable<ObjectId> candidates;
        if (picked.Status == PromptStatus.OK)
            candidates = picked.Value.GetObjectIds();
        else if (picked.Status == PromptStatus.Error)
            candidates = AllOfModelspace(db);   // Enter with nothing selected
        else
            return null;
        return Sendable(ed, db, candidates);
    }

    /// <summary>
    /// What was selected before the command started (its command needs
    /// `CommandFlags.UsePickSet`), without the decoration layers; null where
    /// nothing was, or nothing that can be sent. The selection is cleared, so
    /// it is not left highlighted while the run is asked about.
    /// </summary>
    public static ObjectId[]? Preselected(Editor ed, Database db)
    {
        PromptSelectionResult implied = ed.SelectImplied();
        if (implied.Status != PromptStatus.OK || implied.Value == null) return null;
        ed.SetImpliedSelection(Array.Empty<ObjectId>());
        ObjectId[] kept = Sendable(ed, db, implied.Value.GetObjectIds());
        return kept.Length > 0 ? kept : null;
    }

    /// <summary>
    /// What to send on a loaded job: a selection, which becomes the job's
    /// drawing - anything of the job not selected is gone from it - or Enter
    /// for nothing, the run going on from the job's drawing as the server has
    /// it. Never the decoration layers. Null when cancelled, or when all that
    /// was selected is decoration.
    /// </summary>
    public static ObjectId[]? SelectForJob(Editor ed, Database db)
    {
        PromptSelectionResult picked = ed.GetSelection(new PromptSelectionOptions
        {
            MessageForAdding = "\nSelect the drawing to send (it becomes the job's drawing), "
                               + "or Enter to run from the job's drawing as it is: ",
        });
        if (picked.Status == PromptStatus.Error) return Array.Empty<ObjectId>();   // Enter
        if (picked.Status != PromptStatus.OK) return null;
        ObjectId[] kept = Sendable(ed, db, picked.Value.GetObjectIds());
        if (kept.Length == 0)
        {
            SayNothingToSend(ed);
            return null;
        }
        return kept;
    }

    /// <summary>Why a selection sent nothing: all of it was what never goes.</summary>
    public static void SayNothingToSend(Editor ed)
    {
        ed.WriteMessage("\nNothing selected can be sent: AutoDraw's own layers never go, "
                        + "nor anything the server cannot carry.");
    }

    // The entity types the server reads (`_entity_to_feature` in
    // autodraw_server's automation/record_dxf.py), by DXF name. It refuses a
    // drawing holding anything else rather than lose it - Layout Replace
    // erases all that was sent - so the rest is never sent, and so never erased.
    private static readonly HashSet<string> Carried = new(StringComparer.OrdinalIgnoreCase)
    {
        "LINE", "POINT", "ARC", "CIRCLE", "TEXT", "MTEXT", "LWPOLYLINE", "POLYLINE",
    };

    /// <summary>
    /// What of `candidates` goes to the server: not the decoration layers, and
    /// not what the server cannot carry (blocks, dimensions, hatches ...),
    /// which stays in the drawing untouched and is said so.
    /// </summary>
    public static ObjectId[] Sendable(Editor ed, Database db, IEnumerable<ObjectId> candidates)
    {
        var kept = new List<ObjectId>();
        var left = new SortedDictionary<string, int>();
        foreach (ObjectId id in WithoutDecoration(db, candidates))
        {
            string kind = id.ObjectClass.DxfName;
            if (Carried.Contains(kind)) kept.Add(id);
            else left[kind] = left.TryGetValue(kind, out int n) ? n + 1 : 1;
        }
        if (left.Count > 0)
            ed.WriteMessage("\nNot sent, and left as they are - the server cannot carry them: "
                            + string.Join(", ", left.Select(pair => $"{pair.Value} {pair.Key}")) + ".");
        return kept.ToArray();
    }

    public static ObjectId[] WithoutDecoration(Database db, IEnumerable<ObjectId> candidates)
    {
        var decoration = new HashSet<string>(AutoDrawVisualizer.DecorationLayers,
                                             StringComparer.OrdinalIgnoreCase);
        var kept = new List<ObjectId>();
        using (Transaction tr = db.TransactionManager.StartTransaction())
        {
            foreach (ObjectId id in candidates)
            {
                if (tr.GetObject(id, OpenMode.ForRead) is Entity ent && !decoration.Contains(ent.Layer))
                    kept.Add(id);
            }
            tr.Commit();
        }
        return kept.ToArray();
    }

    public static List<ObjectId> AllOfModelspace(Database db)
    {
        var ids = new List<ObjectId>();
        using (Transaction tr = db.TransactionManager.StartTransaction())
        {
            BlockTable bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            BlockTableRecord ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            foreach (ObjectId id in ms) ids.Add(id);
            tr.Commit();
        }
        return ids;
    }

    /// <summary>
    /// A server timestamp as local time, briefly; nothing when there is none.
    /// The server writes UTC without saying so, hence assumed.
    /// </summary>
    public static string When(string? iso) =>
        DateTime.TryParse(iso, System.Globalization.CultureInfo.InvariantCulture,
                          System.Globalization.DateTimeStyles.AssumeUniversal, out DateTime at)
            ? $" [{at:d MMM HH:mm}]"
            : "";

    /// <summary>
    /// Ask each value the operation still needs, with the prompt its type
    /// calls for, into `inputs`. One asked per item goes under its item's
    /// number, which is how the server reads it back. False when cancelled.
    /// </summary>
    public static bool Ask(Editor ed, List<OperationInputDTO> fields, JObject inputs)
    {
        foreach (OperationInputDTO field in fields)
        {
            if (field.Rejected != null && field.Rejected.Type != JTokenType.Null)
                ed.WriteMessage($"\n{field.Rejected} was not accepted.");

            JToken? value = AskOne(ed, field);
            if (value == null) return false;

            if (field.Item.HasValue)
            {
                if (inputs[field.Key] is not JObject perItem)
                {
                    perItem = new JObject();
                    inputs[field.Key] = perItem;
                }
                perItem[field.Item.Value.ToString()] = value;
            }
            else
            {
                inputs[field.Key] = value;
            }
        }
        return true;
    }

    private static JToken? AskOne(Editor ed, OperationInputDTO field)
    {
        string label = "\n" + (string.IsNullOrWhiteSpace(field.Label) ? field.Key : field.Label);
        bool hasDefault = field.Default != null && field.Default.Type != JTokenType.Null;

        switch (field.Type)
        {
            case "integer":
            {
                var options = new PromptIntegerOptions(label);
                if (field.Min.HasValue) options.LowerLimit = (int)Math.Ceiling(field.Min.Value);
                if (field.Max.HasValue) options.UpperLimit = (int)Math.Floor(field.Max.Value);
                if (hasDefault) { options.DefaultValue = field.Default!.Value<int>(); options.UseDefaultValue = true; }
                PromptIntegerResult said = ed.GetInteger(options);
                return said.Status == PromptStatus.OK ? new JValue(said.Value) : null;
            }
            case "length":
            case "number":
            {
                // A length can be picked off the drawing as well as typed.
                PromptDoubleResult said;
                if (field.Type == "length")
                {
                    var options = new PromptDistanceOptions(label)
                    {
                        AllowNegative = !(field.Min >= 0),
                        AllowZero = !(field.Min > 0),
                    };
                    if (hasDefault) { options.DefaultValue = field.Default!.Value<double>(); options.UseDefaultValue = true; }
                    said = ed.GetDistance(options);
                }
                else
                {
                    var options = new PromptDoubleOptions(label)
                    {
                        AllowNegative = !(field.Min >= 0),
                        AllowZero = !(field.Min > 0),
                    };
                    if (hasDefault) { options.DefaultValue = field.Default!.Value<double>(); options.UseDefaultValue = true; }
                    said = ed.GetDouble(options);
                }
                return said.Status == PromptStatus.OK ? new JValue(said.Value) : null;
            }
            case "choice":
            case "boolean":
            {
                bool yesNo = field.Type == "boolean";
                List<string> choices = yesNo ? new List<string> { "Yes", "No" } : field.Choices ?? new();

                // A keyword is one word of letters and digits, so a choice
                // like a fabric's name is picked from a numbered list instead.
                if (choices.Any(choice => !choice.All(char.IsLetterOrDigit)) || choices.Count > 6)
                {
                    for (int i = 0; i < choices.Count; i++) ed.WriteMessage($"\n  {i + 1}. {choices[i]}");
                    int? defaultAt = hasDefault ? choices.IndexOf(field.Default!.ToString()) + 1 : null;
                    int? number = PickNumber(ed, label, choices.Count, defaultAt > 0 ? defaultAt : null);
                    return number.HasValue ? new JValue(choices[number.Value - 1]) : null;
                }
                var options = new PromptKeywordOptions(label + " [" + string.Join("/", choices) + "]");
                foreach (string choice in choices) options.Keywords.Add(choice);
                if (hasDefault)
                {
                    options.Keywords.Default = yesNo
                        ? (field.Default!.Value<bool>() ? "Yes" : "No")
                        : field.Default!.ToString();
                    options.AllowNone = true;
                }
                PromptResult said = ed.GetKeywords(options);
                if (said.Status != PromptStatus.OK) return null;
                string answer = string.IsNullOrEmpty(said.StringResult)
                    ? options.Keywords.Default
                    : said.StringResult;
                return yesNo ? new JValue(answer == "Yes") : new JValue(answer);
            }
            default:
            {
                var options = new PromptStringOptions(label + ": ") { AllowSpaces = true };
                if (hasDefault) { options.DefaultValue = field.Default!.ToString(); options.UseDefaultValue = true; }
                PromptResult said = ed.GetString(options);
                return said.Status == PromptStatus.OK ? new JValue(said.StringResult) : null;
            }
        }
    }
}
