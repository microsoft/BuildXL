---
name: agency-schedule-runs
description: Show the Agency cron schedules of BuildXL.Internal, or another Azure DevOps repository, and the jobs they ran in the past days as a Markdown report grouped by agent, with job outcomes, verdicts, token usage, and links. Use when asked about Agency scheduled jobs or runs, schedule history, how scheduled agents are doing, or why a schedule such as daily-dependency-updates failed.
---

# Agency scheduled runs

Report what a repository's Agency cron schedules did recently. BuildXL.Internal defines its
schedules in `.azuredevops/policies/agency-schedule.yml`. The bundled script reads data only
through `agency remote schedules` and `agency remote schedule-jobs`. Do not trigger, cancel, or
reconfigure schedules or jobs as part of this skill.

## Generate the report

From the repository root, run:

```powershell
pwsh -NoProfile -File .github/skills/agency-schedule-runs/scripts/Show-AgencyScheduleRuns.ps1 -Days 7
```

- `-Days` (1-365, default 7) sets how many days back to include, by job creation time. Convert
  the user's period, such as "this week" or "since Monday", to whole days, rounding up.
- `-Name` limits the report to the schedule with that exact name, such as
  `daily-dependency-updates`.
- `-Organization`, `-Project`, and `-Repository` select another repository. They default to
  `mseng`, `Domino`, and `BuildXL.Internal`.

If `pwsh` is not available, run the script with
`powershell -NoProfile -ExecutionPolicy Bypass -File` and the same arguments.

The script needs the Agency CLI (`agency`) on `PATH` and read permission on the repository. Each
Agency call takes several seconds, so the script usually runs for one to two minutes. Use a
timeout of at least 180 seconds and wait for it rather than starting it again. If it fails,
report the command and its error output. Never present a failure as "no runs".

## Present the report

Show the script's Markdown output as printed, without rewriting, reordering, or truncating it.
Then add a short analysis. When the report covers more than one agent, organize the analysis by
agent, in the report's order, and then cover the schedules without runs:

- Group recurring failure reasons from **Outcome details** and count the runs each affects.
- Separate errored runs, which Agency did not complete, from failed runs, where the agent ran
  but the verdict is `Failure`.
- Compare the run times with each schedule's cron to find missing occurrences. Run times are
  local, as noted in the header, while the cron uses the schedule's time zone. An occurrence is
  skipped when the repository is at its concurrency limit for scheduled jobs or the dispatch
  fails, and Agency does not replay missed occurrences. Occurrences before a schedule's first
  run may predate the schedule, so check the history of its configuration file before
  reporting them as missed.
- Point out dispatch failures and runs still in progress.
- Offer to drill into specific runs.

Base conclusions on the report and the logs, and label anything else as a hypothesis.

## Read the report

- Runs are grouped by the agent recorded on each job. The overview table lists each agent's
  schedules, run counts, and latest run; each agent's section then has a subsection per
  schedule. An agent is labeled with its name and type, such as `dependency-updates` (Repo),
  where `Repo` means the agent is defined in the repository's `.github/agents/`. An agent
  bundled in a plugin is named `plugin:name`. Jobs that name no custom agent ran on Agency's
  default agent and are grouped under _default_. A schedule whose agent changed during the
  window appears under each agent it used.
- Agency reports an agent only on the jobs a schedule creates, so configured schedules without
  runs in the window are listed last, under **Schedules without runs in this window**. That
  includes a schedule whose every firing in the window failed to dispatch.
- **Job outcome** (`jobOutcomeType`, or the state while the job runs) says whether Agency ran
  the job and, if it did not, who is responsible: `UserError` points at the user's side, such
  as configuration, and `InfraError` at Agency. **Verdict** (`result`) is a classifier's
  judgment of whether the agent achieved its task. A run can have job outcome `Succeeded` and
  verdict `Failure`. Do not infer infrastructure health from the verdict, or the quality of the
  work from the job outcome.
- **Dispatch** is `OK` unless recent firings failed to start a job. A failed firing creates no
  job. Its reason usually names a missing service principal, missing consent, or insufficient
  Azure DevOps permissions. Agency clears the failure once a firing dispatches a job.
- **Last fired** can advance even when an occurrence is skipped, so confirm a run in the table.
- The report omits durations because a job's `updatedAt` can change long after it finishes.
  Use the pipeline link for timing.

## Drill into a run

Use the job ID from **Outcome details**:

- `agency remote get <jobId>` prints the job's details as JSON.
- `agency remote logs <jobId> --output <file>` saves the session's chat history and tool diffs
  as JSON. The file is about 100 KB and takes about 15 seconds to download, so save it outside
  the repository rather than printing it. The agent's final report is usually the summary it
  passed to `task_complete`:

  ```powershell
  $logs = Get-Content <file> -Raw | ConvertFrom-Json
  $logs.chatHistory.items | Where-Object { $_.functionName -eq 'task_complete' } |
      Select-Object -Last 1 | ForEach-Object { $_.arguments.summary }
  ```

  If there is no `task_complete` call, read the last assistant `TextContent` items.
- `agency remote logs <jobId> --format archive --output <directory>` downloads the full raw
  logs, including `events.jsonl`, process logs, and MCP logs, as a ZIP file.
- The **session** link opens the run in the Agency hub, and the **pipeline** link opens its
  Azure DevOps build. Runs on an Agency-managed dynamic pipeline have a **pipeline logs** link
  to that pipeline's log lines instead.
