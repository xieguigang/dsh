---
name: workspace-inventory
description: Inventory the files of the current workspace and summarise them by extension, total size and the largest entries. Use it when the user asks what is inside the workspace, wants a quick overview before deeper analysis, or needs to know which data files are available.
version: 1.0.0
author: harness-workbench
tags: [workspace, inventory, filesystem, powershell]
---

# Workspace Inventory

Give the user a factual, compact picture of what is inside their workspace:
which file types exist, how much space they take, and which files are the
largest. This skill is read-only: it never writes or deletes anything.

## Execution Flow

1. Call `execute_skill_script` with `skill_name = workspace-inventory` and
   `script_name = scripts/inventory.ps1`.
2. Pass `args` only when you need something other than the defaults:
   - `-Path "<absolute folder>"` to inventory a sub folder
   - `-Top 20` to change how many largest files are listed
3. The script prints a text report followed by a JSON block. Read the JSON
   block: it has `totalFiles`, `totalBytes`, `byExtension` and `largest`.
4. Summarise for the user in their language:
   - the number of files and the total size
   - the three or four dominant extensions
   - the largest files, with their paths
5. If the workspace is empty, say so plainly instead of inventing content.

## Input Specification

- `Path` (optional): an absolute folder path. Defaults to the environment
  variable `HARNESS_WORKSPACE`, which the workbench sets to the workspace root.
- `Top` (optional): an integer, the number of largest files to report.
  Defaults to 10.

## Output Specification

The script writes to stdout:

- a short human readable header,
- one line per extension: `ext  count  size`,
- then a fenced JSON object with `workspace`, `totalFiles`, `totalBytes`,
  `byExtension` (`[{ ext, count, bytes }]`) and `largest`
  (`[{ path, bytes }]`).

## Constraints

- Never modify the workspace from this skill; it is read-only by design.
- Paths inside the JSON are relative to the workspace, so quote them exactly
  as they appear when you talk about them.
- The script skips the `.harness` folder: it holds workbench logs, not user data.
- If `execute_skill_script` is denied by the sandbox policy, tell the user that
  the sandbox needs a higher policy (or a one-off confirmation) and stop.
