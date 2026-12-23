# AGENTS GUIDE

This file is for whoever - person or agent - works on this repo next. It is the
map, the contract with the server, and the list of things that have already
cost somebody an afternoon.

## What this is

A C# AutoCAD plugin (.NET 8, AutoCAD 2025), loaded with `NETLOAD`, driven
entirely from AutoCAD's command line. It is the CAD-side client of
**autodraw_server**: it submits the drawing, asks the server to take steps, and
lays the drawing the server sends back into the open document.

It holds no drawing logic of its own. Every decision about what is drawn, where
and why belongs to the server. This side transfers, erases, redraws, and asks
the designer the questions the server said to ask.

## The other half, and where the contract is written

The server is a separate repo - `C:\repos\autodraw_server`. The wire contract
lives there and nowhere else:

- `automation/AUTHORING.md` **section 6b** - pieces, object ids and groups. Read
  this before touching `PieceGroupService`.
- `automation/AUTHORING.md` **section 3** the step contract, **9** what survives
  a step, **9a/9b** what a step hands out.
- `automation/record_dxf.py` - the actual reader and writer of the XDATA this
  plugin parses. If you are unsure what a stamp looks like, read
  `_identity_tags` and `_encode` rather than guessing.

There are no tests here and no way to check a guess about the contract locally.
Read the server's source; it is a short walk and it is authoritative.

## Layout

`README.md` is the designer's guide to the commands, kept current.
`Notes/Structure.txt` is **out of date** - it names files and commands
(`ProjectData.cs`, `UiRenderer.cs`, `ADLSC`, `ADSSC`) that no longer exist.
Trust this section instead.

| File | What it is |
| --- | --- |
| `autodraw.cs` | `IExtensionApplication`. Builds the two global statics, `autodraw.Auth` and `autodraw.AutoDraw`, on load. |
| `Commands/AuthCommands.cs` | `ADLOGIN`, `ADLOGOUT`, `ADWHOAMI`. |
| `Commands/JobCommands.cs` | `ADOPEN`, `ADSTATUS`, `ADBACK`, `ADFORWARD`, `ADNOTE`, `ADLOG`, and `ADOPTIONS` (class `Options`). |
| `Commands/RunCommands.cs` | `ADRUN` and `ADCONTINUE`: free runs on a selection and runs on a loaded job. |
| `Commands/RecipeCommands.cs` | `ADRECIPE`. |
| `Commands/MeshCommands.cs` | `ADNAMEMESH`: appends `Name = J<n>` to the `MELIAR_MPANEL` XDATA of every PolygonMesh that has none (Join Mesh leaves it blank, and a flattened panel names its mesh in `Model TL = <name>,...`). Local only; nothing sent. |
| `Commands/JobView.cs` | Laying a job's drawing in, holding a stop, the status line. |
| `Commands/Prompts.cs` | Every prompt the commands share: choosing what to run, asking an operation's inputs by type, selecting what to send. |
| `Services/Job.cs` | The open job: project, mode (None/Loaded/Attached), drawing it is at, what waits, last run. Filled only from server replies. |
| `Commands/AutoDrawCommands.cs` | The older step automation, `ADSTEP*`. Being retired. |
| `Services/OperationService.cs` | The server's operations endpoints, free and project: catalogue, run, history, and exporting and erasing a selection. |
| `Services/ApiService.cs` | HTTP. Bearer token on every request, refreshed first when it has lapsed and retried once on a 401; `BaseUrl` defaults to `http://127.0.0.1:5001/api` - never `localhost`, which tries IPv6 first and costs two seconds a connection against a Flask listening on IPv4 only. |
| `Services/AuthService.cs` | Login, token, role. A 10-minute access token in memory; the refresh token is the login, spent for a new one on every refresh (server: `api/auth/tokens.py`). |
| `Services/TokenStore.cs` | The refresh token between AutoCAD runs, DPAPI-encrypted in `%LOCALAPPDATA%/autodraw/session.bin`. |
| `Services/AutoDrawService.cs` | One method per automation endpoint, plus the session's project and branch. |
| `Services/DxfTransferService.cs` | Erase, export, import. The mechanics of the redraw. |
| `Services/AutoDrawVisualizer.cs` | The INFO status board and the NOTES panel. |
| `Services/OperationGridService.cs` | All positioning of the states laid in beside one another. Every state is laid in exactly as the server sent it, its AUTODRAW stamp kept, with the placement mark `AUTODRAW_PLACED` added (`Mark`: the state's artifact id, 0 for a free run's; the lay-in it came with, numbered up through the drawing; how far it has been moved from where the server made it). The mark never keeps anything out of a send: `OperationService.Export` takes it off, and on a loaded job moves the entity back by it first, so the server sees the drawing where it made it. A loaded job in Stack asks `states=full` and `Append`s: each operation's drawing after the newest one laid in, then the job's drawing now unless it is the last laid in already, each after the last (right, tops level, or down running Down) - the first ever with its top-left at the origin. Nothing laid in before is moved or erased; only `ADOPEN` Load (`JobView.LayIn(fresh: true)`) clears the drawing, and with nothing laid in only the newest ADOPTIONS History operations are. In Grid it asks `states=1` and lays what each row drew, operations by items, beside the job's drawing where it was made, all laid again every lay-in. A free run in Stack: `LayBeside`. Imports read the entities laid in off the clone's `IdMapping` (`DxfTransferService.ImportFileIds`), never by searching modelspace. |
| `Services/PieceGroupService.cs` | One group per drawn piece, rebuilt after every redraw. |
| `Services/ClearanceHaloService.cs` | The guide a designer nests against: half the server's gap, drawn round each piece. |
| `Services/DrawingCache.cs` | Every full-scope state the server sends, on disk under `%LOCALAPPDATA%\autodraw\cache\<project>\`, keyed by artifact + layout + direction; and the earlier-state pictures. Auto `ADSTEPFORWARD` plays the states ahead from it and catches the record up with one `forward` at the end. Never evicted: a state never changes. A loaded job in Stack keeps each whole state the operations endpoints send as a DXF file (`<id>_state.dxf`, `KeepFull`) and names the newest 400 as `held` on every request (`OperationService.LaidOut`), so the server sends only the new ones - the drawing in hand too (`drawing_held`) - and `JobView.LayIn` lays each in straight from its file (`FindFull`); a held drawing whose file has gone erases nothing and forgets the folder. `ADRESET` forgets the folder, as the server reuses deleted ids. |
| `Models/*.cs` | DTOs, mirroring the server's JSON. No logic. |

## The commands

| Command | What it does |
| --- | --- |
| `ADLOGIN` / `ADLOGOUT` / `ADWHOAMI` | Auth only. |
| `ADOPEN` | Open a job (`Job`, `Services/Job.cs`). **Load** asks the server for the project's drawing (`GET .../operations/drawing`) and lays it in whole (`JobView.LayIn`): runs then go on the project and are kept on its history. **Attach** lays nothing in: free runs on the selection take their answers from the project (`project_id` on the free run) and write a line in its log. **Data** is Attach writing nothing at all: no log line, and ADNOTE/ADLOG refused (`Job.Writable`) - even reading the log makes the job a run. Attach and Data check the job with the read-only `GET /project/<id>`, for the same reason. Attach is the default when the drawing already has work in it, so a hand drawing is never wiped by accident. Enter closes the job. |
| `ADSTATUS` | Login, mode, options, last run, and `Job.Status()` - the one line every command ends with. |
| `ADRUN` | Run an operation or recipe - names typed in (commas, answers in brackets; a unique start of a name is written out in full, `Prompts.Named`), a number from **List**, **Again**/Enter (`Job.Last`, with its answers, so nothing is asked twice) or **Part** (a recipe from a step, `start`; on a loaded job `OnJob(rerun: true)` sends no drawing, only `rerun=1`: the server moves the run back to the drawing that step was last run on (`operation_runs.rerun_base`) and runs from it as a new branch; attached or free it is an ordinary run on the selection from that step). Loaded: `OnJob` - nothing goes unless it is selected (`Prompts.SelectForJob`): Enter runs from the job's drawing as the server has it, and a selection goes back with `base_artifact_id` as the job's drawing - the server takes it whole (`operation_runs.submit`), so anything of the job not selected is gone from it; the result is laid in after what is there. The prompt comes before any request: the catalogue is fetched only for a number, Part, List or a short name, and kept for the session (`OperationService.Catalogue`; afresh on List, ADRECIPE, a recipe saved, or a name not on it). Otherwise `Free` - the selection made before ADRUN (`UsePickSet`, `Prompts.Preselected`, read before any prompt and not used on a loaded job), else the one asked for (Enter for all), goes to the free endpoint, always `layout=replace`, so the result comes back where it was made; Layout Replace erases exactly what was sent and lays it there, Stack leaves it and `OperationGridService.LayBeside` moves the result beside it, with each state along the way (`states=1` + `steps_depth`) laid in between as it came, stamps and all, captioned; `needs_selection` asks for each item's geometry in turn. Every run sends `pause` (`reviews`, or `each` with Pause Each). |
| `ADCONTINUE` | Go on with `Job.Paused` from `paused.next`; with nothing waiting on a loaded job, it asks to go on with `Job.GoesOn` instead - the server's `goes_on` (the recipe whose step made the drawing laid in, from the step after; held in `JobView.Adopt`), from this drawing as it is, a new branch where it has ways on. A free run's stop lives only here (with its `facts`, since the free server keeps nothing); a job's comes back from the server as `waiting` whenever it is laid in, so ADCONTINUE works after a restart, from another machine, or after a save drew a shade sail up to MPanel. Refused (a check after a review), it still waits at the same step. Does not change what ADRUN Again repeats. On a loaded job it goes on as `OnJob`: what is selected goes back as the job's drawing, Enter for nothing. With a job attached it sends `select=1`. Where the next step works over the whole job the server asks no items: a free run is answered `needs_drawing` and selects once (`SelectToSend`). Otherwise the server's `needs_selection` has each item selected (`SelectEachItem`) and sent as `drawing_<item>` - on a loaded job with the rest of what was selected beside them as `drawing`. The server never gives new geometry to an item itself: ADRUN gets the same `needs_selection` whenever an item-by-item operation meets something a person added that no item claims, and both paths (`SendAndLayIn`, `OnJob`) select each item then. Enter at an item's selection (`SelectEachItem` -> `LeaveOut`) leaves it out of the rest of the run: it joins `Job.RunSkip`, which `OperationService.WithSkip` writes into the answers as `skip_items` on every send, so a stop keeps it and ADCONTINUE starts from the stop's `skip_items`. A new ADRUN starts with none and Again does not repeat them. The server (`operations.run`) sets those items' geometry aside and puts it back unchanged, and tells entry points, which pass over them keeping the job's numbers. |
| `ADBACK` / `ADFORWARD` | Along a loaded job's history, an operation at a time (the server passes over an operation's per-item rows). ADBACK asks first: Enter for one (`JobView.OneBack`, off `Job.History`), else an ADLOG number or an operation's name (its newest run before now), read off `GET .../operations/log` - the entry's artifact id. Stacked with every state it needs kept, it lays that drawing in from the cache first (`JobView.FromCache`) and then sends `back` with `to` and `base_artifact_id`; a reply with nothing new is only adopted (`JobView.Adopt`), anything else laid in, and a refusal (moved on elsewhere) lays the job in where it is. ADFORWARD asks `GET .../operations/next` first (`ways_on`: each way on, newest first, with `ahead` and its tip - metadata only), refuses if the job moved on elsewhere, lists them where there are several, asks Step/End where the one chosen runs on, then sends `forward` with `to` and `base_artifact_id`. Every reply's `ways_on` is kept on `Job.WaysOn`; the status line says when there are several. |
| `ADNOTE` / `ADLOG` | The job's log (`POST .../operations/notes`, `GET .../operations/log`): people's notes for the job or an item, and each operation with what it said. Loaded or attached. |
| `ADRECIPE` | Make or change a recipe by typing its steps as ADRUN takes them - `seam_marks, label_panels(height=150)`. An existing one is printed that way first; Enter keeps it. Saving adds the next version, never changes one. The server reads the line (`operations/recipes.py`) - this side sends it as typed. **Save** makes one of a loaded job's last runs. |
| `ADRESET` | Delete a job's operation work: `POST .../operations/reset` (every run of the project, its drawings and notes, and `project_calculated.drawing`), then the drawing's `ADSNAP_` pictures, a waiting stop for the job, and the job itself if it is the one open. The states laid in (`OperationGridService.Clear`: everything with the placement mark, and the captions) must go for the same reason as at `ADSTEPRESET`: the server reuses deleted ids. The step automation's record is `ADSTEPRESET`'s. |
| `ADOPTIONS` | Pause Each/Reviews; Layout Replace/Stack/Grid - a loaded job is always asked for with `layout=replace`, so the server places nothing, and with `states=1` in Stack or Grid; `OperationGridService` lays the history beside the drawing (the server's own `history`, flattened onto AUTODRAW_HISTORY, is no longer asked for): Stack each operation's drawing laid in once along the Direction, Grid with items across - operations only, labelled with the bare operation name; `submitted` rows (changes made in CAD) are not drawn - job-wide rows first, captions on AUTODRAW_CAPTION; Direction; Depth (a free run's in-between states, handed out apart by the server and laid in here in Stack, captioned on AUTODRAW_CAPTION); History (a loaded job stacked: only the newest this many operations laid in on Load, 0 for all); Timing (`TempTiming`'s laps written after every lay-in of a job - kept in for measuring, not temporary). The server places nothing the plugin asks for: every layout is done here. |

The older step automation, being retired, is behind the `ADSTEP` prefix:

| Command | What it does |
| --- | --- |
| `ADSTEPSTART` | Load a project by id and lay its whole drawing in, replacing what is there. The resync of last resort. |
| `ADSTEPSTATUS` | Login, project, next step, and whether the drawing is in step with the record. |
| `ADSTEPCONTINUE` | Submit and take one substep. |
| `ADSTEPRUN` | Submit and run on until something needs a person. One submission and one reply however many steps run. |
| `ADSTEPBACK` | Undo back to a substep. Full resync from the record. |
| `ADSTEPFORWARD` | Redo, without running the step again - the server restores a drawing it already made. |
| `ADSTEPBRANCH` | List the lines of work and load one's tip. |
| `ADSTEPNOTE` | Attach a note to the state now loaded. |
| `ADSTEPRESET` | Delete a project's automation everywhere: the server's reset endpoint (record, meta, every artifact, operation runs included), then this project's `DrawingCache` folder and the drawing's `ADSNAP_` pictures. Use this, not the endpoint alone - SQLite reuses deleted artifact ids, so a cache or picture left behind would be shown for a new state. |
| `ADSTEPSETTINGS` Info | On writes every substep's `description` (else its `method`) under it on the INFO board. The substep waiting on a person shows its own regardless, its cell is outlined in red on AUTODRAW_GRID with "YOUR TURN" and the description written in it, and the command line says the same after every step. Any other state in hand gets a thinner cyan outline. |
| `ADSTEPSTOP` / `ADSTEPSETTINGS` | Stop a playing job; the step automation's own settings (Auto, Tick, Layout, Direction, Gridlines, Info). |

## The redraw contract

Every command that changes state ends in the same shape, and it is the shape to
preserve when adding one:

1. submit the drawing (or just ask, for the ones that do not submit)
2. erase
3. `DxfTransferService.ImportBase64` - the server's DXF, cloned into modelspace
4. one transaction that rebuilds the derived things: **groups**, the INFO board,
   the NOTES panel
5. `ed.Regen()`

There are two erases and the difference matters:

- **`EraseOwned`** removes only entities carrying `AUTODRAW` XDATA, and spares
  anything marked `owner=external`. This is the ordinary `ADSTEPCONTINUE` / `ADSTEPRUN`
  path: the server owns what it drew and regenerates it, and MPanel's mesh is
  left alone because the server cannot redraw it.
- **`EraseAllExcept`** removes everything but INFO and NOTES. Used by `ADSTEPSTART`,
  `ADSTEPBACK`, `ADSTEPFORWARD`, `ADSTEPBRANCH`, and by `ADSTEPCONTINUE` when the server sets
  `Resync` - all cases where the record is authoritative and the server is
  sending the full scope back, MPanel's geometry included.

INFO, NOTES and PANEL_TOLERANCE are decoration. They are excluded from the
submission and from the ordinary erase, and rebuilt from scratch every cycle so
they always describe the state now loaded.

The operations commands (ADRUN, ADCONTINUE) also never send an entity the
server cannot carry - a block, a dimension, a hatch: `Prompts.Sendable` keeps to
the DXF types `record_dxf._entity_to_feature` reads, and says what it left. The
server refuses a drawing holding anything else, as Layout Replace erases all
that was sent; left out here, it is never erased. Keep `Prompts.Carried` in step
with that function. ADOPEN's "is anything drawn" check still counts them.

They are named once, in `AutoDrawVisualizer.DecorationLayers`, and that list is
what every call site passes. It used to be written out at five of them, and the
cost of that was never the repetition - it is that adding a sixth layer and
missing one site submits decoration to the server, which adopts it as geometry
nobody can redraw.

## XDATA: how an entity says what it is

Under the `AUTODRAW` appid, as a run of 1000 strings, one name/value pair each:

```
fid:=178 | tag=spread | object:=1 | item:=0 | panel=P1 | role=panel.cut
```

(Shown on one line for reading. On the entity each pair is its own string -
which is why `EraseOwned` can compare one against `owner=external` exactly.)

- `name=text` - the value is a **string**
- `name:=json` - the value is **JSON-encoded**

The marker is required rather than inferred, and it is not decoration: a panel
id really is the string `"P1"`, so `object:=1` is the number 1, and guessing
would hand either one back as the wrong thing.

What travels:

- **`fid`** - the record's id for this entity, how the server recognises its own
  work coming back.
- **`object`** - which drawn piece the entity belongs to. The machinery's own
  idea, not any product's: a piece is a panel, a doubler, whatever the step
  drew. Unique across the whole drawing, not per step.
- **`owner=external`** - somebody else's geometry, adopted but not regenerable.
  Never erased by `EraseOwned`.
- `tag=`, `role=`, and the product's own identity fields - the plugin does not
  interpret any of these and should not start.

## Groups are rebuilt here, every redraw

A group refers to its members by their **handles**, and handles only survive a
file being *opened*. This plugin parses the server's DXF and clones the entities
into a document that is already open, so they arrive with new handles and the
groups the server sent refer to nothing.

`PieceGroupService.Rebuild(tr, db)` runs at **all five** redraw sites -
`ADSTEPSTART`, `ADSTEPBACK`, `ADSTEPBRANCH`, `ADSTEPFORWARD`, and `Advance`, which is both
`ADSTEPCONTINUE` and `ADSTEPRUN` - inside the transaction that already rebuilds the
board. It needs nothing from the server: it buckets modelspace by each entity's
`object:=` and makes one selectable group per bucket, named `PIECE_<object>`.

Four rules, all of which are easy to break silently:

- **No `object`, no group.** Geometry the server does not own carries no
  `AUTODRAW` XDATA at all, and some that it does own has none on purpose - the
  fabric roll outline and its margin lines, which must not move when a panel is
  dragged.
- **Only `object:=`.** See the marker, above.
- **R2000 or later.** R12 has no objects section, so it cannot carry a group,
  and anything saving down to it drops them with no error. The only file this
  plugin writes is the submission, at `DwgVersion.Current` - keep it that way.
- **Group only what is not grouped, and drop the dead.** A piece already in a
  group keeps it: the states laid in beside one another stay as they were, and
  a copy made in CAD keeps the group AutoCAD gave it rather than joining what
  it was copied from, whose stamps it shares. A piece of a state laid in is
  keyed by its lay-in too (`PIECE_<lay>_<object>`), since every state has the
  same piece numbers. `PIECE_` groups with nothing live left in them are
  deleted, or each redraw would leave the last one's corpses behind.

Nothing reads a group back - the server does not care whether they exist. They
are for the designer at the manual `nest_panels` step, where the job is to slide
whole pieces into a tighter nest: the server has already squared each piece to
the roll and laid the pieces down the fabric, so what is left is translation,
not rotation. A piece is around seventeen entities - cut outline, corner stamps,
the fitting's slits, seam marks, labels - and without a group every move is a
window-select of all seventeen. Anything missed stays behind at the old
position, which is silent, and surfaces much later as a panel missing its
labels.

Because `object` is the machinery's idea rather than a product's, this is the
same loop for every product and every step. Do not teach it what a panel is.

## The clearance halo

Two pieces need a gap between them or a knife has nowhere to go. The server
measures the real outlines and refuses a nest that is too tight; this side
draws the guide, so a designer nesting by eye has something to keep apart
rather than a number to estimate.

`ClearanceHaloService.Rebuild` runs at the same five sites, straight after the
groups - `RebuildDerived` does both, in that order, because the halos are added
to the groups and the groups have to exist first. Then dragging a piece drags
what the designer is keeping clear of.

**They appear only once there is nesting to do, and that needs no rule here.**
Nothing is drawn until some step has published `clearanceMm`, which on a sail
is the step that draws the fabric - the one immediately after the pieces are
laid apart. Going back before it takes the figure off the record again and the
halos go with it. Gating on the fact rather than on a named substep is what
keeps this from having to know a product's pipeline.

- **Half the gap around each piece**, so two halos meeting is exactly the gap.
  Symmetric, so nobody has to remember which of two pieces owns the space.
- **The figure comes from the server.** `AutoDrawService.ClearanceFrom` looks
  for `clearanceMm` anywhere in any substep's published facts. That is the
  whole contract: a product that publishes it gets a guide at half of it, one
  that does not gets none. Nothing here learns what a panel is or which step
  draws the fabric. **Do not put the halved figure in this repo** - then there
  are two owners and they drift.
- **It is a guide and never a verdict.** These are on PANEL_TOLERANCE, red
  and non-plotting and on their own layer so it can be turned off once the
  nesting is done. It is excluded from every submission, so the server never
  sees it. A halo that is
  stale, deleted or a hair off at a corner cannot produce a wrong answer, only
  a wrong-looking drawing.
- **No AUTODRAW XDATA on them.** That stamp means "the server drew this and can
  redraw it". Keeping it off also keeps them out of `CountStamped`, which
  counts the server's entities to tell whether the drawing is in step with the
  record - a halo counted there looks like drift and stops the next step.
- **The outline is the closed curve in the piece**, found on that and not on
  what the server calls it. True of a panel and of a doubler alike, and it
  keeps the rule above about not reading roles.
- **Which way is outwards is not knowable here.** A piece the server mirrored
  comes back wound the other way, so a sign chosen once would shrink every
  piece on half of all jobs and put the halos inside the fabric. Both offsets
  are taken and the larger kept, which cannot be got backwards.
- **A failed offset draws nothing, quietly.** A guide is not worth stopping a
  job for; the server's check is the verdict either way.

## Building, and the NETLOAD lock

```bash
dotnet build
```

References come from `C:\Program Files\Autodesk\AutoCAD 2025\` by hint path, so
AutoCAD 2025 has to be installed. There are no tests and no CI. The build
succeeding and then running it in AutoCAD is the whole of verification.

**The lock.** `NETLOAD` maps the DLL for the life of the AutoCAD session and
.NET cannot unload it, so while AutoCAD is open the build fails on the copy into
`bin\` with `MSB3027 ... locked by: AutoCAD Application`. The compile itself has
already succeeded at that point; only the copy failed. To confirm code compiles
without closing AutoCAD:

```bash
dotnet build --no-incremental -o <some scratch dir>
```

The AutoCAD hint paths are relative (`..\..\Program Files\...`), so they only
resolve from a checkout two folders below the drive root, as
`C:\repos\autodraw_plugin` is. From a git worktree under `.claude\worktrees\`
they miss; build a scratch csproj that compiles this folder's `*.cs` with
absolute hint paths instead.

The iteration loop today is: close AutoCAD, build, reopen, re-`NETLOAD`. Ways
out, in order of effort - **none implemented yet**:

1. **Never build into the file AutoCAD holds.** A post-build copy to
   `%LOCALAPPDATA%\autodraw\run\autodraw_<timestamp>.dll`, and `NETLOAD` that.
   The build never collides, and AutoCAD can stay open while you work.
2. **Stop typing NETLOAD.** A small `acad.lsp` that netloads the newest DLL in
   that folder at startup. The loop becomes edit, build, restart AutoCAD.
3. **No restart at all**: a loader stub, netloaded once, that reads the real
   assembly's *bytes* into a collectible `AssemblyLoadContext` and registers the
   commands itself. Real, but it leans on
   `Autodesk.AutoCAD.Internal.Utils.AddCommand`, which is unsupported and shifts
   between releases, and every reload resets the statics - `autodraw.Auth`
   included, so you log in again each time.
4. **For scripted checks**, `accoreconsole.exe /i test.dwg /s test.scr` is
   headless AutoCAD: seconds to start, a fresh process each run so nothing stays
   locked, and the script can `NETLOAD`, `ADSTEPSTART`, `ADSTEPRUN` and `SAVEAS`. No
   GUI, so it will not replace looking at the drawing.

## Things that have bitten

- **The drawing out of step with the record.** After a restart the session has
  no project while the drawing still holds the work - or worse, the drawing is
  empty while the record holds geometry, and submitting it would report every
  entity as deleted. `CountStamped` against the record's `EntityCount` is the
  check; `ADSTEPSTATUS` prints it and `Advance` refuses on it.
- **`ApiService.BaseUrl` points at Flask directly**, not at Vite. The dev
  server's `/api` proxy only exists while `npm run dev` is running.
- **Stale docs in this repo.** `Notes/Structure.txt` describes a plugin that
  no longer exists. Fix or delete them if you touch them; do not
  believe them.

## Style

Match what is there. Small static services, one job each; comments that say
*why* rather than what; no registries, factories or abstraction layers without a
requirement in hand. The server repo's `AGENTS.md` and
`DEVELOPMENT_PHILOSOPHY.md` set the tone for both halves and are worth reading
once.
