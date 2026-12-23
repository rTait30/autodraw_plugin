# AutoDraw plugin

The AutoCAD side of autodraw_server. It runs the server's **operations** (one
job each - draw a sail's structure, mark seams, nest panels) and **recipes**
(operations in order) on a drawing, and lays the result back into AutoCAD. The
drawing logic is all on the server; this only sends, asks and draws.

## Setup

1. AutoCAD 2025 installed (the references come from its folder).
2. `dotnet build`, then `NETLOAD` the DLL from `bin\Debug\net8.0`.
3. `ADLOGIN`. The server is `http://localhost:5001/api` unless changed.

## The idea: one job open, or none

Everything acts on the job open in this AutoCAD (`ADOPEN`). There are three
ways to work, and `ADSTATUS` always says which one you are in:

| Mode | When | What a run does |
| --- | --- | --- |
| **No job** | A drawing with no job behind it | Works on what you select; asks for everything; keeps nothing. |
| **Data** | Any drawing that just needs a job's fabric, quantities and so on | Works on what you select; the job answers what it can. Nothing at all is written to the job. |
| **Attached** | A job drawn mostly by hand | Works on what you select; the job answers what it can (fabric, quantities) and a line goes in its log. Your drawing is never replaced. |
| **Loaded** | A job the server draws | The job's own drawing is laid in; every run is kept on its history, so you can step back and forward, and pick up where it stopped another day. |

Every command ends with one line saying where things stand and what to do
next, e.g. `Job 124 at draw_work_points@1. shadesail waits at step 3: ADCONTINUE to go on.`

## Commands

| Command | What it does |
| --- | --- |
| `ADLOGIN` / `ADLOGOUT` / `ADWHOAMI` | Log in and out. |
| `ADOPEN` | Open a job by number - **Load** its drawing, **Attach** it to yours, or take its **Data** only. Enter closes it. |
| `ADSTATUS` | Who you are, the job, what is waiting, the options in force. |
| `ADRUN` | Run an operation or recipe: by name, or several names separated by commas - the start of a name is enough where no other starts the same way (`seam_m` for `seam_marks`). Nothing is listed unless you ask: **List** shows the operations and recipes, numbered, freshly from the server, and a number then picks one. Select first and then ADRUN, and a free run (no job loaded) sends that selection without asking. Blocks, dimensions and anything else the server cannot read are never sent - they stay in the drawing as they are, and the command line says how many were left. **Again** (or Enter) repeats the last run with the same answers; **Part** runs a recipe from a chosen step. With a job loaded it goes back to the drawing that step was last run on, runs from there and lays in the result - a new branch, the old work kept in the history (ADBACK/ADFORWARD). Attached or free, it runs on what you select (Enter for the whole drawing), from that step - a copy of any state laid in beside the others included. With a job loaded, an ordinary run sends nothing unless you select it: Enter runs from the job's drawing as the server has it, and what you select becomes the job's drawing (anything of the job not selected is gone from it). |
| `ADCONTINUE` | Carry on with a recipe that stopped for you - or, with nothing waiting, on from any drawing a recipe step made: ADBACK to it, change it if you like, and ADCONTINUE asks to go on with that recipe from the step after, as a new branch from there (the old one stays, ADFORWARD offers both). With a job loaded, select the drawing as you changed it (it becomes the job's drawing), or Enter to go on from the drawing as the server has it. With a job attached you select each item in turn, with whatever you added to it (Enter leaves an item out of the rest of the run: every step after passes over it, and ADCONTINUE goes on leaving it out, so it is never nested) - or, where the next step works on the whole job (after `suggest_nest`), the drawing once - nothing new joins an item unless you select it for that item. ADRUN asks the same whenever something you drew belongs to no item. |
| `ADBACK` / `ADFORWARD` | Step along a loaded job's history. ADBACK asks where to: Enter for one operation, a number from ADLOG, or an operation's name for its newest run before where the job is - one move however far, laid in at once from what is kept (Stack) and only then told to the server. ADFORWARD lists the ways on when there are several - newest first, each with when it was made and how far it runs - and, where the way chosen runs on, asks one operation (Step) or to its end (End); only what is not kept is downloaded. |
| `ADNOTE` | Write a note in the job's log, for the job or one item. |
| `ADLOG` | Read the job's log: what each operation did and said, and people's notes. |
| `ADRECIPE` | Make or change a recipe by typing its steps; **Save** makes one from a loaded job's last runs. |
| `ADRESET` | Development only: delete every operation run of a job - its drawings, branches and notes - on the server, and the states of it laid in here. The drawing is left as it is. |
| `ADNAMEMESH` | Name every MPanel mesh that has no name (`J1`, `J2` ...), so two meshes from Join Mesh can be told apart once flattened. Run it after Join Mesh and before flattening; named meshes are left alone. |
| `ADOPTIONS` | **Pause** Each/Reviews, **Layout** Replace/Stack/Grid, **Direction** Right/Down, **Depth**, **History**, **Timing**. |

### Options (`ADOPTIONS`)

- **Pause** - `Reviews` (default): a recipe stops only at a step marked for a
  person to check. `Each`: it stops after every operation, to step through it.
- **Layout** - `Replace`: the result takes the place of what was sent.
  `Stack`: it is drawn beside it; and a loaded job shows the drawing as it
  stood after each operation, one after another in order (to the right, or
  down running Down), each labelled with the operation, the job's drawing
  now last. Each is laid in once and left where it is: a run, ADBACK or
  ADFORWARD only adds what is not there yet, after the last. `Grid`: what
  each operation drew, with each item in a lane of its own. Every state is
  laid in exactly as the server drew it - its stamps and all - so any of
  them, or a copy, can be selected and run on again; nothing is sent unless
  you select it. Changes made in CAD are kept in the history and the log
  but not laid in as states of their own.
- **Direction** - which way stacked states and the grid run.
- **History** - a loaded job stacked: only the newest this many operations
  are laid in when the job is loaded; 0 (default) for all of them.
- **Timing** - `On`: after every lay-in of a job, write where the time went
  (server, reading the reply, erasing, laying in, regen).
- **Depth** - in Stack, how many of a free run's in-between states to draw,
  between what you selected and the result.

## Examples

**A one-off operation on a hand-drawn job**

```
ADOPEN          124            → Attach
ADRUN           seam_marks     → select the panels
ADRUN           <Enter>        → same again on another selection, same answers
ADLOG                          → "[ADRUN] seam_marks on 14 entities: ..."
```

**Fastest: select, then run by a short name**

```
(select the panels)
ADRUN           seam_m         → runs seam_marks on them, nothing else asked
```

**A small recipe typed in, with an answer given up front**

```
ADRUN   label_panels(height=150), seam_marks
```

**A shade sail, one operation at a time, finished another day**

```
ADOPTIONS  Pause → Each
ADOPEN     124   → Load          (saving the job already drew it up to MPanel:
                                  "shadesail stopped after step 2 of 24: Relax the mesh ...")
  ...model and flatten the sails in MPanel...
ADCONTINUE                             → runs sail_shape, stops after it
ADCONTINUE                             → next operation ... close AutoCAD whenever
ADOPEN     124   → Load          → it says where it waits; ADCONTINUE carries on
```

**Going back and noting why**

```
ADBACK
ADNOTE   "Pocket too tight on sail 2, redo after the hardware change"   → item 195
```

**Running part of a recipe on a selection**

```
ADRUN   Part → shadesail → start at step 14 → select the sails
```

## The older step automation

The older automation that walks a product's fixed steps still works, under the
`ADSTEP` prefix: `ADSTEPSTART`, `ADSTEPSTATUS`, `ADSTEPCONTINUE`, `ADSTEPRUN`,
`ADSTEPBACK`, `ADSTEPFORWARD`, `ADSTEPBRANCH`, `ADSTEPNOTE`, `ADSTEPRESET`,
`ADSTEPSTOP`, `ADSTEPSETTINGS`. It is being retired in favour of operations
and recipes; use it only for jobs already started that way.

## For developers

See `AGENTS.md` for the code map, the contract with the server and the things
that have bitten.
