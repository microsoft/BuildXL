---
name: open-pr
description: Open an Azure DevOps pull request for the current BuildXL.Internal branch. Runs a local Agency Review first, then writes a short description with the motivation, the validation evidence, and a review guide for human reviewers. Use when asked to open, create, raise, or send a pull request, or to send a branch for review. Not for updating an existing pull request or addressing review comments.
---

# Open a pull request

Open a pull request from the current branch into `main` of `mseng/Domino/BuildXL.Internal`. Work
through the steps in order and stop at the first failure. Ask the user before renaming the branch
or committing. Push only after the user approves the title, the description, and the push itself.

- Organization `https://dev.azure.com/mseng`, project `Domino`, repository `BuildXL.Internal`,
  target branch `main`. The `master` branch is stale.
- Pull request URL: `https://dev.azure.com/mseng/Domino/_git/BuildXL.Internal/pullrequest/<id>`.
- GitHub `microsoft/BuildXL` is a public mirror. Never push to it or open a pull request there.

The examples use PowerShell. On Linux, run the same `git` commands from bash.

## 1. Check the branch

These checks only read state, except for the branch rename in step 7.

1. Find the remote of the Azure DevOps repository above in `git remote -v`, and set `$ado` to its
   name. The name varies, and in some clones `origin` is the GitHub mirror. If no remote matches,
   stop and ask the user.
2. Set `$target = 'main'`, run `git fetch $ado $target`, and use `$ado/$target` as the base from
   here on. `origin/main` can be the GitHub mirror, which lags behind.
3. Stop if `git rev-parse --abbrev-ref HEAD` prints `main`, `master`, or `HEAD` (detached).
4. Run `git log --oneline "$ado/$target..HEAD"` to list the commits the pull request will contain.
   If there are none and nothing is pending, stop.
5. Look for commits inherited from another branch, such as a parent feature branch:

   ```powershell
   $branch = git rev-parse --abbrev-ref HEAD
   $self = @($branch) + (git remote | ForEach-Object { "$_/$branch" })
   git rev-list "$ado/$target..HEAD" |
       ForEach-Object { git for-each-ref --contains $_ --no-contains HEAD --format='%(refname:short)' refs/heads refs/remotes } |
       Sort-Object -Unique | Where-Object { $_ -notin $self }
   ```

   Branches that contain `HEAD` build on this branch and are not listed. If a branch is listed,
   show it with the commits it shares, and ask the user whether to wait for its pull request, to
   target it instead of `main`, or to proceed. To target it, the branch must be on `$ado`; set
   `$target` to its name without the `$ado/` prefix and repeat the checks from step 2. Do not
   rebase unless the user asks.
6. Look for an active pull request from this branch with the Azure DevOps tools described
   below. If one exists, report its URL and stop. This skill does not update existing pull
   requests.
7. Check the branch name against the rule in `.github/copilot-instructions.md`: branches are named
   `dev/[username]/[short-kebab-case-description]`, such as `dev/seokur/open-pr-skill`. If
   `$branch` has another form, propose a name that follows the rule, usually with the part of
   `git config user.email` before the `@` as the username. Once the user agrees, rename the branch
   with `git branch -m <name>` and set `$branch` to the new name. Choose a name that is not used
   locally or on `$ado`. If the old name is already on `$ado`, tell the user that the rename leaves
   that remote branch in place.

### Azure DevOps tools

This skill uses the Azure DevOps MCP tools for three operations: list the active pull requests
from a branch, get a pull request, and create one. Choose the tools by their descriptions, and
follow each tool's schema.

If the session has no Azure DevOps tools, stop and tell the user to start the session from the
repository root with `agency copilot --mcp ado`. If a call fails, report the error and stop.

## 2. Commit pending changes

The local review and the pull request cover only commits, so commit the pending work that belongs
in the pull request first.

- Show `git status --short`, and agree with the user on the files to include and the commit
  message. Stage those files by path; do not use `git add -A`.
- Stop and ask about unexpected files, such as build output under `Out\`, logs, temporary files,
  or a regenerated `cg/nuget/cgmanifest.json` that the change does not need.
- Add new commits. Do not amend, squash, or rebase unless the user asks, and never use
  `--no-verify`.

## 3. Run the local Agency Review

The server-side Agency Review runs when the pull request is published and again on every pushed
commit. Running it locally first gives the author a chance to fix findings before reviewers are
notified.

Invoke the `agency-review:agency-code-review` agent once through the task tool. The
`/agency-review` skill does the same, but only the user can run it. Replace `<ado>` and
`<target>` in this prompt:

```text
Review the local commits for a new pull request:
--scope commit-range --commit-range <ado>/<target>...HEAD --target-branch main --default-branch main

Honor all run-level rules in your agent definition: the run directory and artifact contract,
fail-open partial-review behavior, hard stops, the local repository-state read-only invariant,
the read-only constraint on reviewer and critic subagents, and the Step 8 surface routing
contract.
```

- Pass the range in the three-dot form. Without a range, the review finds its base through
  `origin/main`, which can be the lagging GitHub mirror, and then also reviews commits that are
  already in `main`. Keep `--target-branch main` even if `$target` differs. With a range, it
  only selects the review configuration.
- If the agent is not available, the agency-review plugin is not loaded. Stop and tell the user
  to start the session from the repository root with `agency copilot --mcp ado`, which loads the
  plugin through `agency.toml`. Skip the review only if the user says so.
- The review can take 20 minutes or more. Wait for it instead of starting another one. Local runs
  send usage telemetry without code; setting `AGENCY_REVIEW_TELEMETRY_OPTOUT=1` turns it off.
- Show the returned report unchanged. If the review stopped or covered only part of the change,
  say which reviewers did not finish.

Go through every finding with the user. Fix each one in a new commit, or dismiss it with a
reason, before you continue. If a finding is dismissed because the behavior is intended, such as
an intended cache invalidation, state that intent in the description. The local review sees only
the code, while human reviewers and the server-side review also read the description. Run the
review again after fixes only if the user asks.

## 4. Validate

Run tests only when no earlier run covers the final commits.

- Reuse the test runs from this session if no code changed after them. In a new session, ask the
  user what was run.
- Otherwise, including after review fixes, run the smallest relevant tests as described in
  `.github/copilot-instructions.md`. Changes to documentation, comments, or skills need no tests.
- `-TestClass` and `-TestMethod` succeed when they match no tests, so confirm the expected tests
  ran.
- If the build or a test fails, report the command, the symptom, and the errors in
  `BuildXL.err`. Do not work around the failure. The user either fixes it or opens a draft pull
  request that states the failure.

## 5. Write the title and description

Read the whole change with `git diff "$ado/$target...HEAD"` and the code around it. Take the intent
from the commit messages and the conversation, but describe what the code does rather than
restating commit subjects or file names.

The description becomes the squash-merge commit message, which keeps only the first 3,000
characters of the description. Stay below that.

Write the title in the imperative and name the outcome, such as "Fix worker shutdown crash after
orchestrator termination". Do not add a prefix or a trailing period.

Use this structure for the description:

```markdown
<Why the change is needed, then how behavior changes.>

- <Optional: one bullet per distinct behavior change, compatibility or rollout effect, or
  intended side effect.>

## Validation

<What was exercised and what it shows.>

## Review guide

1. Start with `<path or group of files>` - <why it comes first and what to check>.
2. `<path or group of files>` - <why it comes next and what to check>.
3. Tests in `<path>` - <what they cover>.

Skim: `<paths>` - <moved unchanged, renamed, or generated>.
```

### Summary

- Start with the motivation: the problem, incident, or goal. Link an IcM incident or work item
  only if it is known; never invent one.
- Then describe the behavior after the change. Name every behavior change, including any inside a
  refactor or move.
- State intended effects that a reviewer could take for a defect, such as a cache invalidation, a
  changed default, or a format version bump, and why they are intended.
- Leave out what the diff already shows and the history of how the change was made.

### Validation

- Say what was exercised and what it shows, tied to the claims in the summary.
- Use numbers only when they are the evidence, such as a performance measurement with its
  baseline and setup.
- Leave out test counts, lists of routine commands, "build succeeded", "all tests pass", and
  "CI will run".
- Name gaps a reviewer could assume were covered, such as Linux, distributed builds, or
  performance.
- Say so plainly if validation failed or was skipped.
- One line is enough for a change to documentation or skills only.

Avoid: "Ran 412 tests across 6 projects; all passed. The build succeeded."
Prefer: "`OutputDeletedBetweenBuildsIsRerun` fails without the fix and passes with it. Not run on
Linux."

### Review guide

- Order the steps so that each builds on the previous one: the contract or entry point, then the
  core logic, then callers and plumbing, then tests.
- Give each step a path or a group of related files and one clause on why to look there and what
  to check. Do not list every file.
- Put mechanical changes, such as moved, renamed, generated, or reformatted files, on the Skim
  line. If they are in a separate commit, say so, so reviewers can review the commits separately.
- Point out these BuildXL risks when they apply: fingerprint or cache inputs, serialized or
  versioned formats, sandbox file-access observation, orchestrator and worker interaction, hot
  paths, and compatibility of configuration or command-line options.
- For a change to one to three files, one sentence is enough.
- Keep the guide last. If the description runs long, the merge commit then loses only the guide,
  which matters only during review.

### Style

- Use plain ASCII. Some tools write other characters as literal `\uXXXX` text. Use `-` for dashes
  and straight quotes.
- Write short sentences without filler or intensifiers.
- Do not add a diff stat or a list of changed files; the pull request shows them.

Show the title and description to the user and revise them until the user approves. Make the
final question explicit: approving pushes `$branch` to `$ado` and creates the pull request,
published or as a draft (see step 6).

## 6. Push and create the pull request

1. Run `git push --set-upstream $ado "HEAD:refs/heads/$branch"`. Keep the explicit destination:
   with a bare `$branch`, settings such as `push.default=upstream` send the commits to another
   branch, such as `main` or the parent branch it was created from. If the push is rejected, stop
   and report it. Never force-push unless the user asks.
2. Create the pull request into `$target`. Publish it by default; publishing notifies reviewers
   and starts the server-side Agency Review. Create a draft instead if validation failed or was
   skipped, or if the user asks. Do not add reviewers, work items, labels, or auto-complete
   unless the user asks. Pass source `refs/heads/<branch>`, target `refs/heads/<target>`, the
   title, the description, and the draft flag to the tool that creates pull requests.
3. If creation fails with `TF401179`, a pull request from this branch already exists. Report its
   URL and stop.

## 7. Report

- Read the pull request back with the tool that gets a pull request. Check that the title and
  description match what the user approved, with nothing cut off and no `\uXXXX` text.
- Report the URL. A published pull request gets server-side Agency Review comments; a draft gets
  them once it is published.
- Offer the `finish-pr` skill, if available, to drive the pull request to completion.
- Follow "Improving these instructions" in `.github/copilot-instructions.md`.
