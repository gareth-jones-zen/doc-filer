# doc-filer

Converts documents saved into a staging folder to markdown, and files them into a repo by
filename rules. Teams transcripts (.docx or .txt), OneNote pages saved as HTML, Word forms,
reports, PowerPoint decks (with their pictures): name the file by a convention, save it to staging, and it lands in the right folder
of the repo under the right name.

It pairs with [teams-transcripts](https://github.com/gareth-jones-zen/teams-transcripts),
which fetches transcripts into the same staging folder. The two meet at the folder: the
fetcher knows nothing about the repo, and this tool knows nothing about Teams.

It runs on Windows (x64).

## Install

Nothing else is needed: no .NET, and no pandoc.

1. Download `doc-filer-<version>-win-x64.zip` from [Releases](https://github.com/gareth-jones-zen/doc-filer/releases),
   and check it against `SHA256SUMS.txt` beside it.
2. Unzip it to a folder that will stay put, such as `%LOCALAPPDATA%\Programs\doc-filer`. The scheduled task
   (`autostart`) runs the program from there.
3. Run the commands below from that folder, or add it to your `PATH`.

It holds two programs: `doc-filer.exe`, for a console, and `doc-filer-background.exe`, the same
program with no window, which the logon task runs. Beside them are `filters\` (the shipped Lua
filters), `styles\` (the PDF stylesheet) and `pandoc\`.

**To upgrade while the watcher runs:** rename `doc-filer.exe` and `doc-filer-background.exe` to `.old` (Windows
lets you rename a program that's running, but not overwrite it), unzip the new release into the same folder, then run
`doc-filer autostart restart`. That stops the watcher, waits for it to exit and starts the new version, keeping the
task as it was. Delete the `.old` files afterwards. (Or `doc-filer autostart off`, unzip, then `autostart on` with the
same options.)

**pandoc comes with the tool**: pandoc 3.13, the official Windows release, unchanged. pandoc is
GPL-2.0-or-later, by John MacFarlane and contributors. Its licence travels with it
(`pandoc\pandoc-3.13\COPYING.rtf`, `COPYRIGHT.txt`), and the source is at
<https://github.com/jgm/pandoc/releases/tag/3.13>.

## Running it

```powershell
doc-filer --config C:\path\to\doc-filer.toml              # file whatever is new
doc-filer --config C:\path\to\doc-filer.toml --dry-run    # say what it would do, write nothing
doc-filer --config C:\path\to\doc-filer.toml --self-test  # check the routing rules
doc-filer --config C:\path\to\doc-filer.toml --hook       # file, then run the after-run hook (or hook = true)
doc-filer autostart on --config C:\path\to\doc-filer.toml # watch at every logon, below
doc-filer pdf notes.md                                    # markdown to PDF, below
doc-filer --version
```

Without `--config` it uses `$env:DOC_FILER_CONFIG`, then `doc-filer.toml`, then `doc-filer.json`, in the current
folder. `-v` shows the per-file "unchanged" lines, and `--log <path>` also appends the log to a file (by default, the
config's `log`). `--no-hook` skips the hook and the commit for one run when the config sets `hook = true`.

Exit code `0` on success, `1` if any file failed to convert, `2` on a configuration error,
`3` if another run with the same config didn't finish within 10 minutes, and `4` (watch mode) if
another watcher is already running for the config. Check the summary line, because a failure
part-way through is easy to scroll past:

```
Processing complete: 4 converted, 4 copied, 346 unchanged, 1 failed
```

**Every run also lists staging files no rule matches**, as `WARNING: No rule matches …`. A
misnamed file (`catch up` for `catch-up`, `-part-1` for `-part1`, a double space) otherwise
produces no error and no output, which is the worst failure an ingest tool has.

## How it works

Two stages, and the order matters:

1. **Convert rules** turn each staging file into markdown in a `markdown/` folder inside
   staging, renamed by the rule.
2. **Copy rules** copy the finished markdown, and any originals worth keeping (PDFs,
   decks), into the repo.

A botched conversion never leaves a half-written file in the repo, and re-running is cheap:
a file whose source hasn't changed since last time is skipped, and so is a copy whose
content is identical to what's already there.

## Watch mode

`--watch` stays running and files whatever lands in staging, so nothing waits for someone
to remember to run it.

- **It lists the folders the rules read from on a timer** (`checkEverySeconds`, default 30)
  and compares sizes and modified times. Windows' file-change events aren't used: on
  OneDrive-synced folders they're unreliable.
- **It waits for the folders to stop changing** (`settleSeconds`, default 60) before a run,
  so a file still syncing isn't caught half-written. A new day's run, for the archive rules,
  waits for it too: a new day is usually a laptop waking, when OneDrive has most to catch up on.
- **A file that fails is tried again**, every 5 minutes up to 3 times, before the after-run
  hook hears of it. A settle period can't catch everything (a file OneDrive is still
  downloading can look settled), and without a retry a failed file waits for its next change.
- **It runs the after-run hook** whenever something was written, failed its last try, or a *new* file
  matches no rule. Each unmatched file is reported once, not on every start; what's been
  reported is kept in `%LOCALAPPDATA%\doc-filer\unmatched-<key>.txt`.
- **Config edits take effect without a restart.** A broken edit is logged, and the old
  config stays in use.
- **It logs `alive` once an hour**, so a silent log means a stuck watcher, not a quiet day.
- **One watcher per config.** A second one, started any way, logs that another is already
  running and exits with `4`.
- **One run at a time per config.** A one-off run waits for a watch run to finish, and the
  other way round. Both locks are named mutexes, which Windows releases if the process dies.
- **`[schedule]` (1.6.0), the shared scheduling settings** from background-tools-lib (its README, "[schedule]: the shared
  scheduling settings"), the same keys in every tool. doc-filer is a watcher started at logon, so only `hours`, `days`
  and `end_date` apply: outside them nothing is filed, and what arrived meanwhile is filed once they open. **Default:
  always.** `every_minutes` is refused: it checks the folders in seconds, `[watch] check_every_seconds`, which stays
  in `[watch]` with `settle_seconds`. `autostart status` says if the registered task no longer matches.
- **Just after a wake or logon, a run's passing failure is retried, not logged as an error (1.9.0).** A run that throws
  a transient failure (a folder or file another program had open, the network) within **`settle_minutes`** (top level,
  usually in the base file; default 5, 0 turns it off; background-tools-lib's Settle) of the laptop waking or you
  logging on is logged as `settle: held, not notified: ...` and tried again in the same pass, after 15 seconds then
  every 30, until it works or the window has passed. Still failing after it, it's handled as before (the first run's
  failure stops the watcher; a later run's is logged as `Watch pass failed`), with `(also failing since 08:44, just
  after waking)` on the line. Not to be confused with `[watch] settle_seconds`, the wait for the folders to go quiet.
  The unmatched-file record is replaced in one step, retried while something has it open, and named if it can't be.

### Starting it at logon: `autostart`

```powershell
doc-filer autostart on --config C:\path\to\doc-filer.toml   # watch at every logon, and start it now
doc-filer autostart status
doc-filer autostart restart     # after an upgrade: stop, wait for it to exit, start the new version
doc-filer autostart off
```

- **`on` registers a Task Scheduler task, `doc-filer watch`,** that runs as you, only while you're logged on, and needs no admin rights.
- **The task runs `doc-filer-background.exe --watch` directly.** It has no window, so there's nothing to close by accident, and stopping the task stops the watcher itself.
- **The task:**
  - catches up a missed start;
  - restarts the watcher if it crashes (three times, five minutes apart);
  - is never stopped for running too long.
- **`--log <path>`** sets the log; the default is `%LOCALAPPDATA%\doc-filer\doc-filer.log`. Running `on` again with another config replaces the task.
- **`on` and `off` also stop any other doc-filer watcher on the same config**, however it was started (a `--watch` at a console, say), so only the task's runs.
- **`status`** shows whether the watcher is running, when it last started, and how it last ended.
- **`off`** stops it and removes the task.
- **A change Task Scheduler refuses** (or a task that's another copy's) is one line, with "Run `autostart on` again in a minute." where retrying may help, and exit 1 (1.9.1). A missing config is still exit 2.

## Archiving old files

A folder that collects a file a day, such as meeting preps, is only useful if it holds what's
current. An `archive` rule moves dated files out of a repo folder once they're older than a keep
window, into an archive beside them:

```jsonc
"archive": [
  { "folder": "meetings/notes", "keepDays": 14, "to": "archive/{yyyy}-{mm}" }
]
```

- **`folder`** is relative to the repo root. Only its top level is looked at, so files already archived stay put.
- **The date comes from the filename:** `match` is a regex over the name without its extension, with a `(?<date>)` group in `yyyy-mm-dd`. The default reads a leading date. A file with no date is left alone.
- **`keepDays`** defaults to 14, and **`extensions`** to `[".md"]`. **`to`** is relative to `folder`, with `{yyyy}`, `{mm}` and `{dd}`.
- **It never overwrites or deletes.** A file whose destination already exists stays where it is, with a warning.
- **It runs on every run, and in watch mode once a day** when the date changes, so it needs no files to arrive.
- **Moves go to the after-run hook** as `moved`, and with a `git` section they're committed (below). Git sees them as renames, so `git log --follow` keeps the history.
- **`commitMessage`**, with a `git` section, is the archive commit's subject: `{count}` (files moved), `{folder}` and `{keepDays}`. The default is `Archive {count} file(s) from {folder} older than {keepDays} days`.

## The after-run hook

For anything else the repo wants done with new files (beyond committing them, above), a config's
`afterRun` names a command that does it:

```jsonc
"afterRun": ["python", "tools/doc_filer_hook.py"]
```

It runs from the repo root, in watch mode always and after a one-off run only with
`--hook`, whenever the run wrote into the repo, archived a file, failed a file, or found a
new unmatched file. It gets a JSON report on stdin:

```json
{
  "config": "C:\\…\\doc-filer.json",
  "repoRoot": "C:\\…\\my-repo",
  "written": ["meetings/catch-ups/jane-smith/2026-10-20.md"],
  "moved": [{ "from": "meetings/notes/2026-10-01-prep.md", "to": "meetings/notes/archive/2026-10/2026-10-01-prep.md" }],
  "failed": ["C:\\…\\Staging\\Notes\\Broken file 2026-10-20.docx"],
  "unmatched": ["C:\\…\\Staging\\Notes\\Jane Smith catch up 2026-10-21.docx"],
  "summary": "1 converted, 1 copied, 680 unchanged, 1 failed"
}
```

`written` is relative to the repo root, and lists a file only when its content changed. Its output goes to the log,
prefixed `hook:`.

**Several commands** (1.4.0): give a list of them, and each gets the same report in turn (one failing doesn't stop the
next):

```toml
after_run = [
  ['meeting-summaries-background.exe', '--config', 'meeting-summaries.toml', 'hook'],
  ['meeting-preps-background.exe', '--config', 'meeting-preps.toml', 'hook'],
]
```

**The tool raises its own problems** (1.4.0), so a hook needn't: `notify = true` notifies a new staging file no rule
matches (once) and a file it couldn't convert (in watch mode, once its retries are used up); a `[review]` section
(background-tools-lib's ReviewQueue: `file`, `source`, `lock`) also raises the unmatched files as an `unmatched` item,
with `files` and `title`, for whoever reads the queue to rename them or add a rule.

**Anything outside ASCII is written as `\uXXXX`** (`"Zo\u00EB"`, for "Zoë"), so the hook's stdin is pure
ASCII whatever the console's code page. Any JSON reader turns it back.

## Committing to git: `git`

If the repo is a git repository, a `git` section commits what each run files into it, and nothing else:

```jsonc
"git": {
  "repo": "..",                                    // the repository's top, relative to the config file
  "push": true,                                    // optional (default false): push after each commit
  "trailers": ["Co-Authored-By: Name <name@example.com>"]   // optional: the message's last lines
}
```

It commits after every run that filed or archived something, in watch mode always and after a one-off run only with
`--hook`, **after the after-run hook**, so a hook that looks at what git sees as changed (new transcripts, say) still
sees the files before they're committed.

- **Archive moves first**, one commit per archive rule, as renames, with the rule's `commitMessage` as the subject and
  `Moved by doc-filer's archive rule (tools/doc-filer.json).` below it. Only moves of files git already tracked are
  committed: a file that was never committed moves but stays uncommitted.
- **Then the files written**, and of those only the ones git sees as changed, so nothing else changed or staged in the
  repository is swept up. The message names each file by its folder and name, in git status's order (changed files git
  already tracks first, then new ones):

  ```
  Ingest leads-catch-up 2026-11-10, one-to-ones 2026-11-17

  Filed automatically by doc-filer (tools/doc-filer.json).

  Co-Authored-By: Name <name@example.com>
  ```
- **A commit that fails** (a hook in the repository refusing it, say) is logged and notified: "Archived, not committed"
  or "Filed, not committed". The files stay where they were filed. **A push that fails** is only logged; the commit
  stays. `"commit": false` keeps the section but commits nothing; with no section, nothing is committed.
- **A repository a sync client (OneDrive) has rolled back is refused** (1.9.4, background-tools-lib's `SyncRollback`):
  the commit is refused before anything is staged, so nothing older is committed over recent work. It's a commit that
  fails, as above ("git: not committing: ..." in the log, then the notification); the files stay filed. Repair the
  repository first (`right-hand repair-git` where the kit is installed).
- **git not set up is quiet, not a failure**: with a `git` section but no git installed, or a `repo` that isn't a git
  repository, or a folder *inside* one rather than its top (nothing is committed into a repository the folder only
  sits in), the files are filed and archived as usual, one line says "git: not committing: ..." (once a process: once
  a logon for the watcher), and nothing is notified, whatever `notify` says. After `git init`, run
  `autostart restart` for the watcher to start committing.
- **No upstream, no push**: with `push` on and a branch with no upstream (no remote), the commit stays and no push is
  tried; one log line says so.
- It's [background-tools-lib](https://github.com/gareth-jones-zen/background-tools-lib)'s `RepoCommit`: git is run from
  the PATH, every path is literal, another git holding the index is waited for briefly, and the log has counts and the
  commit id, never contents.

## Sharing settings with other tools: `base`

Several tools on the shared library can keep common settings in one file, named at the top of each tool's settings
(`base = "base-config.toml"`, relative to the settings file). **TOML settings only**; a JSON config can't name one.

- **The base's `[paths]` are variables** for this tool's paths, looked up before the environment: with
  `EA_LOCAL = "%LOCALAPPDATA%/claude-ea"` there, `log = '%EA_LOCAL%/doc-filer.log'` works here.
- **Its other settings that doc-filer knows and doesn't set itself are used** (top-level keys such as `log` or `hook`);
  settings it doesn't know are left out, so one base serves tools that use different parts of it.
- **A table such as `[git]` applies only if this file has that section too**, even empty (`[git]` on its own line):
  the base's keys fill it in, this file's own keys winning.
- A base that's missing or can't be read is a config problem, reported as any other. The loader is
  [background-tools-lib](https://github.com/gareth-jones-zen/background-tools-lib)'s `PyCompat.BaseSettings`.

## The shared activity journal (1.7.0)

With **`journal_file`** set (top level, or in the base file so every tool shares it: by convention
`journal_file = "%EA_LOCAL%/journal.jsonl"`), each file doc-filer files or archives is also **one JSON line in a
journal shared by the tools**, written through background-tools-lib's
[ActivityJournal](https://github.com/gareth-jones-zen/background-tools-lib#activityjournal), for a "while you were
away" view. Without it, nothing is written (the default).

```json
{"id":"5be01c9a2f47","when":"2026-11-25T09:14:03.120+00:00","tool":"doc-filer","what":"file","by":"auto","subject":"meetings/series/team-sync/2026-11-25.md","why":"new","sensitivity":"private"}
```

| `what` | When | `rule`, `why` |
|---|---|---|
| `file` | a copy rule wrote a file into the repo: new, or over an older copy because the staging file changed | `why`: `new`, or `replaced the older copy: the staging file changed` |
| `archive` | an archive rule moved a dated file into its archive | `rule`: the archive rule's `folder`; `why`: `dated more than <keepDays> days ago` |

- **Only what really happened**: never a dry run. `by` is `auto` for the watcher's runs, `hand` for a run from the
  command line. Converting into staging, the hook, the git commit and `pdf` write no line.
- **`subject` is the file's path in the repo** (an archive move's `from -> to`), as the log shows it. A path can name a
  person or a meeting, so lines are `"sensitivity": "private"` by default (a screen shown to others hides the subject).
  A copy rule, person copy template or archive rule can set **`sensitivity`**: `normal`, `private` or `restricted`
  (the whole line hidden: reviews, anything about a person's performance, health or pay). An unknown value is a config
  problem.
- **No `undo`**: the next run would file or archive it again while the staging file and the rules are as they are.
  To take a file back out, remove it from staging too (or change the rule).
- **Writing it never fails the run**: a problem is logged (`WARNING: journal: ...`) and the run carries on. Reading the
  journal back (since a time, by tool) is the library's `Journal.Read`; the file's format is in its README.

## The config

All behaviour lives in one file, kept with the repo it serves, not here: **TOML** (since 1.2.0, like the other tools
on the shared library), or JSONC (comments allowed), chosen by the extension. See
[examples/doc-filer.example.json](examples/doc-filer.example.json); in TOML the same settings take snake_case names
(`source_root`, `[[person_convert_templates]]`, `lua_filter`, `[[self_test]]`), and a regex is best written as a
'literal string', which needs no escaping:

```toml
base = "base-config.toml"   # optional: settings shared with other tools
source_root = 'C:\Users\me\OneDrive\Staging'
repo_root = '..'
log = '%LOCALAPPDATA%/doc-filer/doc-filer.log'
hook = true

[[convert]]
from = 'Notes'
match = '^Ad-hoc (?<label>.+?) (?<date>\d{4}-\d{2}-\d{2})(?<part>-part\d+)?$'
extensions = ['.docx']
to = 'markdown/ad-hoc'
name = '{date}-{label}{part}'
```

| Setting | What it is |
|---|---|
| `base` | TOML only, optional: a file of settings shared with other tools (above) |
| `sourceRoot` | The staging folder, absolute |
| `repoRoot` | The repo, relative to the config file |
| `pandoc` | pandoc's executable, relative to the config file. Empty means `$env:DOC_FILER_PANDOC` if set, then the copy beside the exe, then `pandoc` on the PATH |
| `people` | `{ "initials", "destination" }` for each person whose files are named by initials. Each is expanded through the person templates |
| `personConvertTemplates`, `personCopyTemplates` | Rules generated once per person, with `{initials}` and `{destination}` |
| `convert`, `copy` | Everything else |
| `afterRun` | The hook command, or a list of them, above |
| `notify`, `review` | The tool raising its own problems (1.4.0), above |
| `git` | Commit what's filed and archived (above): `repo`, `commit`, `push`, `trailers` |
| `watch` | `checkEverySeconds`, `settleSeconds` |
| `log` | The log file for every run and the watcher (`autostart on` uses it); relative to the config, `~` and `%VARIABLES%` expanded. `--log` wins |
| `hook` | `true`: a one-off run runs the hook and the git commit too, as `--hook` does, so a run by hand leaves the repo as the watcher would |
| `journalFile` | The shared activity journal (1.7.0, above), usually from the base; relative to the config, `~` and `%VARIABLES%` expanded |
| `settleMinutes` | Minutes after a wake or logon in which a run's transient failure is retried quietly (1.9.0, "Watch mode"); usually from the base; 0 to 60, default 5, 0 off |
| `archive` | Folders whose old dated files move into an archive (above) |
| `selfTest` | Routing checks, below |

**Rules are all-match, not first-match.** A filename two convert rules match is converted
twice, to both destinations. Use negative lookaheads to carve exceptions out of a general
rule, and add a self-test case for each.

**Convert rules** match a regex against the filename without its extension, scanning `from`
(relative to `sourceRoot`): its top level, or with `recurse` its subfolders too:

| Group | Meaning |
|---|---|
| `(?<date>)` | required: `yyyy-mm-dd` or `yyyy-mm` |
| `(?<label>)` | optional: topic, person or series name |
| `(?<part>)` | optional: the `-part2` suffix on a split recording |

`to` (relative to `from`) and `name` are templates over `{date}`, `{label}` (spaces
underscored), `{label-slug}` (kebab-case) and `{part}`. Matching ignores case, because
hand-typed names drift.

Per-rule settings, all optional:

| Setting | What it does |
|---|---|
| `converter` | `Pandoc` (default), `Copy` for `.txt` that needs no conversion, or `Pptx` for PowerPoint decks (1.8.0, below) |
| `recurse` | (1.8.0) Scan `from`'s subfolders too, each file's output keeping its subfolder under `to`: one rule for a folder per event, say. Off by default |
| `format` | pandoc output format, `markdown` by default. `gfm` for anything with tables: pandoc's markdown writes complex tables as grid tables, which render as a wall of `+---+` everywhere else |
| `inputFormat` | Overrides the format picked from the extension. `.html` is read as `html-native_divs-native_spans`, which strips a browser-saved page's layout wrappers; a OneNote rule sets `html`, because OneNote writes bold as a styled span |
| `luaFilter` | A pandoc Lua filter: a path relative to the config, or the name of one shipped in `filters/` |
| `wrap` | pandoc `--wrap`: `none` keeps one line per bullet |
| `prettify` | `false` switches off the Teams transcript clean-up. Use it for anything that isn't a transcript (never applied to a `Pptx` rule) |
| `drop` | `Pptx` only: regexes (.NET, as `match` is; `(?i)` for any case) for paragraphs, titles and notes to leave out, such as a classification label on every slide |
| `pictures` | `Pptx` only: `true` pulls the deck's pictures out into `<name>-assets/` beside the markdown. Off by default |
| `maxPictureMb` | `Pptx` with `pictures`: the most a deck's pictures may come to (default 20); past it the largest are left out and listed |

**Copy rules** copy files with matching `extensions` from `from` (relative to `sourceRoot`)
to `to` (relative to the repo). `recurse` keeps subfolders, which is how per-person and
per-series folders come through. `sensitivity` (1.7.0) is the journal's for what the rule files (above).

## PowerPoint decks: `converter = "Pptx"` (1.8.0)

A `.pptx` is converted to markdown slide by slide by [background-tools-lib](https://github.com/gareth-jones-zen/background-tools-lib)'s
`Decks` (the converter sharepoint-files uses too), straight from the deck's Open XML: no pandoc, no Office. Its output
is GitHub markdown (its tables are pipe tables), so `format`, `inputFormat`, `luaFilter` and `wrap` don't apply, and
`prettify` is never run on it.

```toml
[[convert]]
from = 'Briefings/Ad-hoc'
match = '^(?<label>.*?) ?(?<date>\d{4}-\d{2})$'
extensions = ['.pptx']
to = '../markdown/ad-hoc'
name = '{date}-{label-slug}-deck'
converter = 'Pptx'
drop = ['(?i)^classified as confidential$']   # a label on every slide
pictures = true                               # the deck's pictures in <name>-assets/ beside it
# max_picture_mb = 20

[[copy]]                                      # the copy rule brings the pictures with the markdown
from = 'Briefings/markdown/ad-hoc'
extensions = ['.md', '.png', '.jpg', '.gif']
to = 'reports/ad-hoc'
recurse = true
```

**What it writes:**

```yaml
---
title: "AI collaboration"                    # the first slide's title (else the file's name)
source: "Openreach CP AI session 2026-11.pptx"
slides: 14
converted: 2026-12-01
pictures: [3, 9]   # slides with a picture or object this markdown doesn't show: open the deck for them
pictures_left_out: ["slide-07-1.png (6.2 MB)"]   # over max_picture_mb, largest first (only when any)
---

# AI collaboration

## Slide 1: AI collaboration
...
```

- **The slides:** `## Slide N: <title>` (`(hidden)` after a hidden one's), text in reading order, bullets nested by
  level, tables as pipe tables, charts as their title and a table of their data, SmartArt as bullets, speaker notes
  quoted. Only slides are read, never layouts or masters. A slide with no readable text says to see the original deck.
- **`pictures:`** lists the slides a reader should open the deck for: a picture not pulled out (with `pictures` off,
  every picture), an embedded object, or a chart or SmartArt with nothing readable in the file. Charts and shapes drawn
  in PowerPoint aren't pictures: their text and data are all the markdown has.
- **With `pictures = true`**, each picture placed on a slide that is PNG, JPEG or GIF is written to
  `<name>-assets/slide-07-1.png` (the first slide it's on, then its place there in reading order) and linked where it
  sits, `![Slide 7, picture 1: <alt text>](<name>-assets/slide-07-1.png)`, so a picture-only slide reads as its
  pictures. **The same image on several slides is written once.** Not taken: EMF, WMF, TIFF and SVG (the slide says
  `[picture (EMF, not extracted)]` and is listed in `pictures:`), anything on a layout or master (logos, backgrounds),
  and icons smaller than 150 pixels on both sides. A deck converted again replaces its `-assets` folder in staging; the
  repo's copy keeps any picture it no longer has, as copy rules never delete.
- **The size cap:** past `max_picture_mb` for one deck, the largest pictures are left out, said on their slides and
  listed in `pictures_left_out`, so a photo-heavy deck can't bloat the repo.
- **A failure is any other file's:** a file that isn't really a deck (renamed, corrupt, password-protected) or one still
  syncing is a failed conversion, retried by the watcher and then notified. **Nothing half-written reaches a copy
  rule:** the markdown and pictures are written as `<name>.md.partial` and `<name>-assets.partial/` (which no rule
  takes), then moved into place, the markdown last; a run that dies part-way is done again by the next.
- **A deck open in PowerPoint** leaves a `~$` lock file beside it, which no rule converts or reports.

## Self-test

`--self-test` checks every `selfTest` case against the rules without touching any files:
the name must match exactly one rule and land where expected. For a `recurse` rule (1.8.0), `file` can name a
subfolder of `from` (`'2026-03 Expo/Keynote.pptx'`), and `folder` then ends with it too
(`'../markdown/conferences/2026-03 Expo'`).

```jsonc
{ "from": "Notes", "file": "AB 1-2-1 2026-08-19-part1.docx",
  "folder": "markdown/AB/one-to-ones", "name": "2026-08-19-part1.md",
  "why": "Split recordings keep their suffix" }
```

**Run it after every config change.** A name matching two rules is the failure most likely
to file something in the wrong place without anyone noticing.

## Markdown to PDF: `pdf`

```powershell
doc-filer pdf notes.md                        # writes notes.pdf beside it
doc-filer pdf notes.md --css my.css           # your own stylesheet
doc-filer pdf deck-notes.md --image-width 1200   # shrink big images, in the PDF only
doc-filer pdf notes.md --output C:\out\notes.pdf
```

pandoc (the bundled copy) turns the markdown into one self-contained HTML page, and headless
Edge, or Chrome, prints it. No LaTeX, and no config needed. The default look is
`styles/document.css`: A4, Segoe UI, and images fitted to the column and never split across
pages.

**Every way this went wrong before failed silently, so it checks instead of trusting:**
- **YAML frontmatter is dropped first**; pandoc would otherwise print the title twice. A file without frontmatter is left as it is.
- **Images are found relative to the markdown file.** If pandoc can't fetch one, the run fails and names it, rather than writing a PDF with the images missing (89KB against 832KB, with thirteen screenshots).
- **The old PDF is deleted before printing**, so one held open in a viewer fails the run rather than being passed off as new.
- **Edge's exit code is ignored** (it's non-zero on corporate-policy noise). The file has to exist, start `%PDF-` and be over 10KB.

`--image-width` is worth it on image-heavy documents: a 131-slide conference write-up was 18MB at full size. JPEGs are re-saved at quality 72; the originals aren't touched.

**What it leaves: the PDF, and nothing else.** Each run works in a folder of its own,
`%LOCALAPPDATA%\doc-filer\pdf-work\<12 hex>\`, never in `%TEMP%`: pandoc's input and HTML, the shrunk images, Edge's
profile (`--user-data-dir`, so headless Edge doesn't make a `HeadlessEdg*` profile in `%TEMP%`) and the temp folder
pandoc and Edge are given (their `TMP` and `TEMP`, so Edge's `scoped_dir*` folders land there too). The folder is
deleted when the run ends, tried for about five seconds because Edge holds files for a moment after it exits. If it
still can't go, the run says so on stderr (the PDF is still made) and a `pdf` run more than a day later deletes it;
only folders named as a run's are touched. `pdf-work\` itself stays, empty.

Exit code `0` on success, `1` if the PDF couldn't be made, `2` for a bad argument.

## Shipped filters

| Filter | For |
|---|---|
| `flatten-tables.lua` | Word forms built from layout tables. Expands merged cells, flattens each cell to one line and unwraps one-column boxes, so the result is pipe tables, not raw HTML. Content-preserving: **verify a change against the plain-text word set of real forms**, because `blocks_to_inlines` silently drops nested lists |
| `onenote-clean.lua` | OneNote pages saved as HTML. Keeps bold, drops styling spans, removes U+FFFC. Needs `"inputFormat": "html"` |

## The transcript clean-up

`TranscriptPrettifier` tidies pandoc's markdown from a Teams .docx (stray escapes, media
placeholders, speaker names split across lines). **Its steps run unchanged and in the same
order** as the original implementation: every transcript already filed was produced by
them, so a change would show up as a diff across all of them the next time one was
reprocessed. Add new steps at the end.

## Comparing two builds

Two hidden options, left out of the usage text, for checking that a change to the tool
changed nothing it shouldn't have:

- **`--dump-config`** prints the loaded config, person templates expanded, one line per value.
  It walks every public property, so a setting the JSON reader failed to bind shows up as a
  difference. Run it with both builds and diff the output.
- **`pdf … --keep-html <path>`** also saves pandoc's intermediate HTML, with the images
  embedded (shrunk, with `--image-width`). The PDF itself carries timestamps, so compare this.

## Building

It's .NET 11, published as Native AOT. It needs [background-tools-lib](https://github.com/gareth-jones-zen/background-tools-lib)
checked out beside this repository (or set the `BackgroundToolsLib` property to a checkout elsewhere), then:

```
dotnet test -c Release
dotnet publish src/DocFiler.Console -c Release -r win-x64 -o out
dotnet publish src/DocFiler.Background -c Release -r win-x64 -o out
```

`out\` is then the same as an unzipped release: the build unpacks pandoc from
`vendor/pandoc-3.13-windows-x86_64.zip` into `pandoc\` and copies `filters\` and `styles\`
beside the exes. A plain `dotnet build` does the same into its output folder, so
`dotnet run --project src/DocFiler.Console -- …` works from a checkout. pandoc stays zipped in
the repository because `pandoc.exe` (about 240MB) is over GitHub's 100MB file limit.

**To upgrade pandoc:**
1. Download the release's `pandoc-<version>-windows-x86_64.zip`, and check it against the SHA-256 digest GitHub shows for the asset.
2. **Compare the old and new versions' output on real files of every kind you convert** (transcripts, forms with `flatten-tables.lua`, OneNote pages). A changed output rewrites every file the next time it's reprocessed.
3. Replace the zip in `vendor/` (the build insists on exactly one), and update the version and licence path in this README.

**The tests' temp space** is background-tools-lib's shared `tests/Shared/TestTemp.cs`, linked into the test project:
each run's folders are under `%TEMP%\tool-tests\DocFiler.Tests\<run>\` and go when the run ends (`TOOL_TESTS_KEEP=1`
keeps them to look at). A test asks `TestTemp.NewFolder`, `NewFile` or `RunFolder`, never the system's temp folder;
`TempUseTests` checks that. The pdf command's work folder is pointed into it too (`Pdf.WorkRoot`).

A tag `v*` builds, tests and publishes a release: the zip, the two exes, `SHA256SUMS.txt` and a
build provenance attestation.

## Layout

```
global.json                   the SDK (11.0.100, later feature bands allowed)
Directory.Build.props         shared settings: net11.0-windows, warnings as errors, AOT analysers, where background-tools-lib is
build/pandoc.targets          unpacks pandoc beside the exes on build and publish
src/DocFiler/                 the tool, as a library
  Cli.cs                      arguments, config discovery, --version
  Autostart.cs                autostart on | off | restart | status (WinBackground's ScheduledTask)
  TomlConfig.cs               a TOML config, read into the same model as the JSON one
  FilerConfig.cs              config model, person-template expansion, validation
  DirectoryProcessor.cs       the two stages, the archive rules, the unmatched-file check
  Filer.cs                    one locked run, then the hook
  Watcher.cs                  watch mode
  AfterRunHook.cs             runs the hook with the JSON report (WinBackground's Shell.Run)
  Json.cs                     JSON by source generation: the config, the hook report
  ConfigDump.cs               --dump-config
  RunLock.cs                  the run and watch locks (WinBackground's NamedLock)
  Log.cs                      the log
  Bundled.cs                  finds the pandoc beside the exe
  FileNameMapper.cs           filename → folder and name
  TranscriptPrettifier.cs     Teams markdown clean-up
  SelfTest.cs                 routing checks from the config
  DeckConverter.cs            converter = "Pptx": a deck to markdown and its pictures (background-tools-lib's Decks)
  Pdf.cs                      the pdf command
src/DocFiler.Console/         doc-filer.exe
src/DocFiler.Background/      doc-filer-background.exe (no window)
tests/DocFiler.Tests/         xUnit tests
filters/                      shipped pandoc Lua filters
styles/                       the pdf command's default stylesheet
vendor/                       pandoc, zipped
examples/                     an example config
```
