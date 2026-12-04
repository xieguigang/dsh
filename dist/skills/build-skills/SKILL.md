---
name: build-skills
description: Turn a workflow the user describes into a new installable skill of this workbench. Use it when the user says they want to make a skill, save a workflow for reuse, automate a repeating routine, or asks "can you remember how to do this next time" - interview for the steps, write the package with create_skill, then verify the skill system recognises it.
version: 1.0.0
author: harness-workbench
tags: [skill-authoring, meta, workflow, automation]
---

# Build Skills

This skill turns "here is how I usually do it" into a real skill package on
disk: a folder with a `SKILL.md` router header and a numbered execution flow,
optionally plus reference documents and scripts. Afterwards the user can call
the workflow by name in any later session, instead of re-explaining it.

A skill is the only way this workbench gains capability, so treat every skill
you write as a small, reviewable plugin: one job, a precise trigger line, and
instructions another model can follow without you.

## Execution Flow

### 1. Interview until the workflow is unambiguous

Read what the user already told you and only ask for what is genuinely
missing. You need five things:

- **Goal** - the outcome the user wants, in one sentence.
- **Trigger** - the kind of request that should make a model pick this skill.
  Ask for the words the user would actually type, in their own language.
- **Inputs** - what the skill receives: a folder, a file, a URL, a number, a
  sentence, or nothing at all.
- **Steps** - the workflow itself, in the user's order.
- **Output and stop condition** - what the answer looks like, and how the model
  knows the job is finished.

If the user says "just do what I did last time", inspect the current session
and the workspace to recover the steps instead of guessing.

### 2. Normalise the steps into an execution flow

Rewrite what the user said as numbered markdown steps. Each step must state
what it does, what it reads, and what it produces. Split a step that contains
two verbs. Keep the user's constraints as constraints, not as steps.

- Good: "2. Read every `*.csv` under the given folder, and collect the column
  names of each file."
- Bad: "2. Look at the data and figure it out."

Never put a level-2 heading inside the flow - use `###` for sub-steps, because
the level-2 headings are the section boundaries of the skill format.

### 3. Decide what the package must ship

Most workflows need only `SKILL.md`. Add files only when they carry real
weight:

- `references/*.md` - long background, a template to fill in, a checklist, or
  a lookup table the model should read on demand.
- `scripts/*` - only for steps that genuinely need code (parsing a binary
  format, scanning thousands of files). Supported extensions: `.py`, `.pyw`,
  `.ps1`, `.sh`, `.bat`, `.cmd`, `.js`, `.mjs`, `.cjs`, `.r`, `.rb`.
  Scripts run with the workspace as working directory and receive
  `HARNESS_WORKSPACE`, `HARNESS_SKILL_NAME` and `HARNESS_SKILL_DIR`.
- Never ship credentials, tokens, or machine specific absolute paths.

If you are unsure whether code is needed, ship instructions only and tell the
user the workflow may need a script later.

### 4. Call `create_skill`

One call writes the whole package and validates it:

```json
{
  "skill_name": "weekly-csv-report",
  "description": "Summarise the csv files of a folder into one markdown table, with row and byte totals per file. Use it when the user asks for a weekly report or a csv overview.",
  "execution_flow": "1. List every *.csv under the folder the user names, defaulting to the workspace root.\n2. Read the header row of each file and record its column names.\n3. Sum the rows and bytes of each file.\n4. Print one markdown table sorted by byte size, then one short paragraph of findings.",
  "input_spec": "- A folder path, absolute or relative to the workspace. Defaults to the workspace root.\n- Optional: a date range used to filter file names.",
  "output_spec": "One markdown table with the columns file, rows, bytes, and columns; followed by a two sentence summary. No raw csv dumps.",
  "constraints": "Read only: never modify or delete a csv. Skip the .harness folder. If no csv is found, say so instead of inventing a table.",
  "tags": "csv, reporting, summary",
  "version": "1.0.0",
  "author": "the user's name, if they gave one"
}
```

Parameter rules:

| Parameter | Required | Notes |
| --- | --- | --- |
| `skill_name` | yes | Lower case ascii letters, digits, `-`, `.`; 1-64 characters; no `..`; must not end with `-shared`. |
| `description` | yes | One factual line. It is the router's only input, so name the trigger words and the user goal. No "powerful", "all in one". |
| `execution_flow` | yes | Numbered markdown steps, no level-2 headings. |
| `input_spec` / `output_spec` / `constraints` | no | Written into `## Input Specification`, `## Output Specification`, `## Constraints`. Concrete limits, formats and failure behaviour belong here. |
| `tags` | no | Comma separated, e.g. `csv, reporting`. |
| `version` | no | Defaults to `1.0.0`. |
| `author` | no | Defaults to empty. |
| `files` | no | JSON array encoded as a string: `[{"path":"references/usage.md","content":"..."}]`. Text extensions only, at most 200 KB per file. Paths must stay inside the skill folder and may not be `SKILL.md` or `manifest.yaml`. |
| `mode` | no | `create` (default) refuses an existing skill; `replace` overwrites it after a backup. |

### 5. Check the result, and fix it when it fails

`create_skill` rescans the skills root and returns json such as:

```json
{"success":true,"skill":"weekly-csv-report","folder":"...","recognized":true,"files":[],"sections":{"executionFlow":312,"inputSpec":80,"outputSpec":95,"constraints":140},"resources":1,"warnings":[],"hint":"call list_skills ..."}
```

- `recognized: true` means the skill system parsed the front matter name and the
  execution flow, so the package is usable.
- A rejected write starts with `Error:`. Read the message and fix the argument,
  then call once more:
  - `not a valid skill name` - rewrite `skill_name` as lower case kebab-case.
  - `already exists` - ask the user whether to overwrite, then pass
    `mode="replace"`. Never replace silently.
  - `escapes the skill folder` - fix the `files` path; keep it relative.
  - `was not recognised` - the call rolled back and removed its files. Shorten or
    simplify the body and retry.
- `warnings` is not a failure: a body above 48000 characters is truncated when
  the skill is loaded, so move the long part into `references/`.
- A `permission denied` / `security policy` result is the sandbox's answer. Tell
  the user which permission is needed and stop; do not retry the same call.

### 6. Confirm with the user

Call `list_skills` to show the new entry (it is already visible in this turn),
and optionally `load_skill` to read back what was written. Then report:

- the skill name and where it lives,
- what it does in one sentence,
- one example request the user can try to invoke it,
- the fact that the skill folder is global, so later sessions see it too.

## Input Specification

From the user you need: the goal, the trigger phrasing, the inputs, the ordered
steps, and the expected output. Anything else can be inferred from the current
conversation and workspace - do not interrogate the user for details you can
already see.

Optional per skill:

- reference documents the user wants shipped (`references/*.md`),
- scripts the user already has, or wants written, for a step that needs code,
- a version number and an author name if the user cares about them.

## Output Specification

The tool writes this layout under the global skills folder:

```text
skills\
  weekly-csv-report\
    SKILL.md              (YAML front matter: name / description / version / author / tags)
    references\*.md       (optional)
    scripts\*             (optional)
```

`SKILL.md` always carries `# Weekly Csv Report`, `## Execution Flow`, and the
optional `## Input Specification`, `## Output Specification`, `## Constraints`
sections, so `load_skill` returns them as separate fields. `list_skills`
returns `{ name, description, version, tags }` per skill; the description shown
there is exactly the line you passed.

Your reply to the user: the skill name, its purpose, the folder, and one
example prompt that triggers it.

## Constraints

- One skill is one job. If the user describes two unrelated workflows, write
  two skills and say so, instead of one skill with a mode switch.
- The `description` is the router's only signal. Write the user's request words
  into it, and keep it factual; a vague description makes the skill unusable.
- Never reuse the name of an installed skill without explicit permission, and
  never pass `mode="replace"` by yourself.
- Never write secrets, API keys, personal data or absolute paths of this
  machine into a skill.
- A skill may ship scripts, but running them still goes through
  `execute_skill_script` and its permission check. Say that when you hand the
  skill over; a `Readonly` session can read the skill but not run its code.
- A sandbox refusal is a decision, not a bug: explain what the write needs and
  let the user decide. Do not loop on the same denied call.
- If the user only asks to run an existing workflow once, prefer the installed
  skill and do not create a new one.
