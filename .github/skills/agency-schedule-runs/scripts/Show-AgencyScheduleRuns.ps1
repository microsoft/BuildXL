<#

.SYNOPSIS
Renders the recent runs of a repository's Agency cron schedules as a Markdown report.

.DESCRIPTION
Lists the Agency schedules configured for an Azure DevOps repository and the jobs they created in
the last -Days days, using the read-only 'agency remote schedules' and 'agency remote schedule-jobs'
commands. Groups the runs by the agent that ran them: an overview table of agents comes first, then
one Markdown section per agent with a subsection per schedule that shows the schedule's definition,
dispatch status, a table of runs (newest first), and each run's outcome description. Configured
schedules without runs in the window come last. Times are in the local time zone.

Requires the Agency CLI ('agency') on PATH and read permission on the repository.

.EXAMPLE

.\.github\skills\agency-schedule-runs\scripts\Show-AgencyScheduleRuns.ps1 -Days 14 -Name daily-dependency-updates

#>
[CmdletBinding()]
param(
    # How many days back to include, by job creation time.
    [ValidateRange(1, 365)]
    [int]$Days = 7,

    # Only include the schedule with this exact name.
    [string]$Name,

    [string]$Organization = 'mseng',

    [string]$Project = 'Domino',

    [string]$Repository = 'BuildXL.Internal'
)

$ErrorActionPreference = 'Stop'

$invariant = [System.Globalization.CultureInfo]::InvariantCulture
$utf8 = New-Object System.Text.UTF8Encoding $false
$separator = ' ' + [char]0x00B7 + ' '
$runningStates = @('Queued', 'ComputeInvoked', 'InProgress')
$defaultAgentLabel = '_default_'

# Icons are built from code points to keep this file ASCII; Windows PowerShell 5.1 reads BOM-less scripts as ANSI.
$statusDisplay = [ordered]@{
    Succeeded  = @{ Icon = [char]::ConvertFromUtf32(0x2705); Label = 'succeeded' }
    Failed     = @{ Icon = [char]::ConvertFromUtf32(0x274C); Label = 'failed' }
    Errored    = @{ Icon = [char]::ConvertFromUtf32(0x26A0) + [char]0xFE0F; Label = 'errored' }
    Cancelled  = @{ Icon = [char]::ConvertFromUtf32(0x1F6AB); Label = 'cancelled' }
    InProgress = @{ Icon = [char]::ConvertFromUtf32(0x23F3); Label = 'in progress' }
    Unknown    = @{ Icon = [char]::ConvertFromUtf32(0x2754); Label = 'unknown' }
}

function ConvertTo-CommandLineArgument([string]$Value) {
    if ($Value -and $Value -notmatch '[\s"]') {
        return $Value
    }

    # Quote per the argv rules that ProcessStartInfo.Arguments is parsed with.
    $escaped = [regex]::Replace($Value, '(\\*)"', '$1$1\"')
    $escaped = [regex]::Replace($escaped, '(\\+)$', '$1$1')
    return '"' + $escaped + '"'
}

function Invoke-AgencyJson([string[]]$Arguments) {
    $startInfo = New-Object System.Diagnostics.ProcessStartInfo
    $startInfo.FileName = $agencyPath
    $startInfo.Arguments = @($Arguments | ForEach-Object { ConvertTo-CommandLineArgument $_ }) -join ' '
    $startInfo.UseShellExecute = $false
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $startInfo.StandardOutputEncoding = $utf8
    $startInfo.StandardErrorEncoding = $utf8

    # agency writes JSON to stdout and its banner and errors to stderr; drain stderr concurrently so neither pipe blocks.
    $process = [System.Diagnostics.Process]::Start($startInfo)
    try {
        $stderr = $process.StandardError.ReadToEndAsync()
        $stdout = $process.StandardOutput.ReadToEnd()
        $process.WaitForExit()
        if ($process.ExitCode -ne 0) {
            throw "'agency $($Arguments[0]) $($Arguments[1])' failed with exit code $($process.ExitCode).$([Environment]::NewLine)$($stderr.Result.Trim())"
        }
    }
    finally {
        $process.Dispose()
    }

    # Parentheses make Windows PowerShell 5.1 enumerate a root JSON array, as PowerShell 7 does.
    return (ConvertFrom-Json -InputObject $stdout)
}

function ConvertTo-LocalTime($Value) {
    if (-not $Value) {
        return $null
    }

    # PowerShell 7 converts ISO 8601 strings to DateTime values; Windows PowerShell 5.1 leaves them as strings.
    if ($Value -is [DateTime]) {
        return $Value.ToLocalTime()
    }

    return [DateTimeOffset]::Parse([string]$Value, $invariant).LocalDateTime
}

function Format-Time($Value) {
    $time = ConvertTo-LocalTime $Value
    if (-not $time) {
        return '-'
    }

    return $time.ToString('ddd yyyy-MM-dd HH:mm', $invariant)
}

function Format-Count([int]$Count, [string]$Noun) {
    if ($Count -eq 1) {
        return "1 $Noun"
    }

    return "$Count ${Noun}s"
}

function Format-Cell($Value) {
    if (-not $Value) {
        return '-'
    }

    return [string]$Value
}

function ConvertTo-SingleLine([string]$Text) {
    return ($Text -replace '\s*[\r\n]+\s*', ' ').Trim()
}

function Get-RunStatus($Job) {
    if ($runningStates -contains $Job.state) {
        return 'InProgress'
    }

    if ($Job.state -eq 'Cancelled' -or $Job.jobOutcomeType -eq 'Cancelled' -or $Job.result -eq 'Cancelled') {
        return 'Cancelled'
    }

    # The job outcome says whether Agency ran the job; the result is the classifier's verdict on the work.
    if ($Job.state -eq 'Failed' -or $Job.jobOutcomeType -eq 'UserError' -or $Job.jobOutcomeType -eq 'InfraError') {
        return 'Errored'
    }

    switch ($Job.result) {
        'Success' { return 'Succeeded' }
        'Failure' { return 'Failed' }
    }

    return 'Unknown'
}

function Get-AgentLabel($Agent) {
    # A job without a custom agent runs on Agency's default agent.
    if (-not $Agent.name) {
        return $defaultAgentLabel
    }

    $name = [string]$Agent.name
    if ($Agent.pluginName) {
        $name = "$($Agent.pluginName):$name"
    }

    $label = "``$name``"
    if ($Agent.type) {
        $label += " ($($Agent.type))"
    }

    return $label
}

function Format-StatusCounts($Runs) {
    $counts = foreach ($status in $statusDisplay.Keys) {
        $count = @($Runs | Where-Object { $_.Status -eq $status }).Count
        if ($count -gt 0) {
            "$($statusDisplay[$status].Icon) $count $($statusDisplay[$status].Label)"
        }
    }

    return $counts -join $separator
}

function Format-TokenUsage($Job) {
    [long]$inputTokens = 0
    [long]$outputTokens = 0
    $hasUsage = $false
    $isPartial = $false
    if ($Job.sessionMetrics.modelMetrics) {
        foreach ($model in $Job.sessionMetrics.modelMetrics.PSObject.Properties) {
            # A null entry means the model's usage is unknown, not zero.
            if ($null -eq $model.Value) {
                $isPartial = $true
                continue
            }

            $inputTokens += [long]$model.Value.inputTokens
            $outputTokens += [long]$model.Value.outputTokens
            $hasUsage = $true
        }
    }

    if (-not $hasUsage) {
        return '-'
    }

    $usage = $inputTokens.ToString('N0', $invariant) + ' / ' + $outputTokens.ToString('N0', $invariant)
    if ($isPartial) {
        $usage += ' (partial)'
    }

    return $usage
}

function Format-RunLinks($Job) {
    $links = "[session]($projectUrl/_apps/hub/ms-1es.Agency.hub#session/$([Uri]::EscapeDataString($Job.jobId)))"

    # Definition ID zero marks a dynamic pipeline: its run ID is not a build ID, and its logs route needs the project ID, not the name.
    $pipelineRun = $Job.pipelineRun
    $projectId = $Job.azDoContext.projectId
    if ($pipelineRun.definitionId -eq 0 -and $pipelineRun.planId -and $projectId) {
        $links += $separator + "[pipeline logs]($organizationUrl/$([Uri]::EscapeDataString($projectId))/_apis/distributedtask/dynamicpipelines/$([Uri]::EscapeDataString($pipelineRun.planId))/logs)"
    }
    elseif ($pipelineRun.definitionId -gt 0 -and $pipelineRun.runId -gt 0) {
        $links += $separator + "[pipeline]($projectUrl/_build/results?buildId=$($pipelineRun.runId))"
    }

    return $links
}

function Format-Dispatch($Schedule) {
    # Agency clears these diagnostics once a firing dispatches a job.
    if (-not $Schedule.lastDispatchFailureReason -and -not $Schedule.consecutiveDispatchFailures) {
        return 'OK'
    }

    $failures = Format-Count ([int]$Schedule.consecutiveDispatchFailures) 'consecutive failure'
    $reason = ConvertTo-SingleLine $Schedule.lastDispatchFailureReason
    return "$($statusDisplay.Errored.Icon) $failures, last at $(Format-Time $Schedule.lastDispatchFailureAt): $reason"
}

function Add-ScheduleDetails($Schedule) {
    $definition = "- Cron: ``$($Schedule.cron)``"
    if ($Schedule.timezone) {
        $definition += " ($($Schedule.timezone))"
    }

    $report.Add("$definition${separator}Config: ``$($Schedule.configFilePath)``")
    $report.Add("- Last fired: $(Format-Time $Schedule.lastFiredAt)${separator}Next fire: $(Format-Time $Schedule.nextFireAt)")
    $report.Add("- Dispatch: $(Format-Dispatch $Schedule)")
}

function Add-RunSection($Runs) {
    $report.Add('')
    $report.Add('| | Created | Job outcome | Verdict | Model | Tokens in / out | Links |')
    $report.Add('|:-:|---|---|---|---|--:|---|')
    foreach ($run in $Runs) {
        $job = $run.Job
        $outcome = $job.jobOutcomeType
        if (-not $outcome -or $runningStates -contains $job.state) {
            $outcome = $job.state
        }

        $model = $job.modelName
        if (-not $model) {
            $model = $job.sessionMetrics.currentModel
        }

        $cells = @(
            $statusDisplay[$run.Status].Icon,
            (Format-Time $run.Created),
            (Format-Cell $outcome),
            (Format-Cell $job.result),
            (Format-Cell $model),
            (Format-TokenUsage $job),
            (Format-RunLinks $job))
        $report.Add('| ' + ($cells -join ' | ') + ' |')
    }

    $report.Add('')
    $report.Add('**Outcome details**')
    $report.Add('')
    foreach ($run in $Runs) {
        $description = $run.Job.outcome.description
        if (-not $description) {
            $description = $run.Job.reason
        }

        $description = ConvertTo-SingleLine $description
        if (-not $description) {
            $description = 'No description yet.'
        }

        $report.Add("- **$(Format-Time $run.Created)** ``$($run.Job.jobId)``: $description")
    }
}

$agencyCommand = Get-Command agency -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $agencyCommand) {
    throw "The Agency CLI ('agency') is not on PATH."
}

$agencyPath = $agencyCommand.Path
$organizationUrl = 'https://dev.azure.com/' + [Uri]::EscapeDataString($Organization)
$projectUrl = $organizationUrl + '/' + [Uri]::EscapeDataString($Project)
$repositoryArguments = @('--organization', $Organization, '--project', $Project, '--repository', $Repository)
$nameArguments = @()
if ($Name) {
    $nameArguments = @('--name', $Name)
}

$originalOutputEncoding = [Console]::OutputEncoding
try {
    # Write UTF-8 so icons and job text survive when the output is redirected or captured.
    [Console]::OutputEncoding = $utf8
}
catch {
    # There is no console to configure; keep the default encoding.
}

try {
    $schedules = @(Invoke-AgencyJson (@('remote', 'schedules') + $repositoryArguments + $nameArguments) | Sort-Object name)

    $toUtc = [DateTime]::UtcNow
    $fromUtc = $toUtc.AddDays(-$Days)
    $jobArguments = @('remote', 'schedule-jobs') + $repositoryArguments + $nameArguments + @(
        '--from', $fromUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", $invariant),
        '--to', $toUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", $invariant),
        '--page-size', '100')

    $jobs = New-Object System.Collections.Generic.List[object]
    $seenTokens = New-Object System.Collections.Generic.HashSet[string]
    $continuationToken = $null
    do {
        $pageArguments = $jobArguments
        if ($continuationToken) {
            $pageArguments = $jobArguments + @('--continuation-token', $continuationToken)
        }

        $page = Invoke-AgencyJson $pageArguments
        foreach ($job in $page.data) {
            $jobs.Add($job)
        }

        # Pages can be short or even empty while more results remain, so follow hasMore until it is false.
        $continuationToken = $null
        if ($page.hasMore) {
            $continuationToken = [string]$page.continuationToken
            if (-not $continuationToken -or -not $seenTokens.Add($continuationToken)) {
                throw "'agency remote schedule-jobs' reported more results without a new continuation token."
            }
        }
    } while ($continuationToken)

    $runs = @($jobs | ForEach-Object {
        $scheduleName = [string]$_.metadata.'AgencySchedule.Name'
        if (-not $scheduleName) {
            $scheduleName = '(unknown schedule)'
        }

        [pscustomobject]@{
            Job      = $_
            Schedule = $scheduleName
            Agent    = Get-AgentLabel $_.agent
            Status   = Get-RunStatus $_
            Created  = ConvertTo-LocalTime $_.createdAt
        }
    } | Sort-Object Created -Descending)

    # Named agents come first, then the default agent; each agent's runs stay newest first.
    $agents = @($runs | Group-Object Agent | Sort-Object @{ Expression = { $_.Name -eq $defaultAgentLabel } }, Name | ForEach-Object {
        [pscustomobject]@{
            Label     = $_.Name
            Runs      = @($_.Group)
            Schedules = @($_.Group | ForEach-Object { $_.Schedule } | Sort-Object -Unique)
        }
    })

    $report = New-Object System.Collections.Generic.List[string]
    $report.Add("## Agency scheduled runs: $Organization/$Project/$Repository")
    $report.Add('')
    $scope = "Last $(Format-Count $Days 'day'), $(Format-Time $fromUtc) to $(Format-Time $toUtc) ($([TimeZoneInfo]::Local.Id))"
    if ($Name) {
        $scope += ", schedule ``$Name``"
    }

    $report.Add("$scope.")
    $report.Add('')
    if ($runs.Count -eq 0) {
        $report.Add('**No runs** in this window.')
    }
    else {
        $scheduleCount = @($runs | ForEach-Object { $_.Schedule } | Sort-Object -Unique).Count
        $report.Add("**$(Format-Count $runs.Count 'run')** from $(Format-Count $scheduleCount 'schedule') across $(Format-Count $agents.Count 'agent'): $(Format-StatusCounts $runs)")
        $report.Add('')
        $report.Add('| Agent | Schedules | Runs | Results | Latest run |')
        $report.Add('|---|---|--:|---|---|')
        foreach ($agent in $agents) {
            $latest = $agent.Runs[0]
            $cells = @(
                $agent.Label,
                ($agent.Schedules -join ', '),
                $agent.Runs.Count,
                (Format-StatusCounts $agent.Runs),
                "$($statusDisplay[$latest.Status].Icon) $(Format-Time $latest.Created)")
            $report.Add('| ' + ($cells -join ' | ') + ' |')
        }

        $report.Add('')
        $report.Add('_Job outcome_ is whether Agency ran the job; _Verdict_ is the classifier''s judgment of whether the agent achieved its task.')
    }

    foreach ($agent in $agents) {
        $report.Add('')
        $report.Add("### Agent: $($agent.Label)")
        foreach ($scheduleName in $agent.Schedules) {
            $report.Add('')
            $report.Add("#### $scheduleName")
            $report.Add('')
            $schedule = $schedules | Where-Object { $_.name -eq $scheduleName } | Select-Object -First 1
            if ($schedule) {
                Add-ScheduleDetails $schedule
            }
            else {
                $report.Add('- Not among the schedules currently configured for this repository.')
            }

            Add-RunSection @($agent.Runs | Where-Object { $_.Schedule -eq $scheduleName })
        }
    }

    # Agency reports a schedule's agent only on the jobs it creates.
    $runScheduleNames = @($runs | ForEach-Object { $_.Schedule })
    $idleSchedules = @($schedules | Where-Object { $runScheduleNames -notcontains $_.name })
    if ($idleSchedules.Count -gt 0) {
        $report.Add('')
        $report.Add('### Schedules without runs in this window')
        foreach ($schedule in $idleSchedules) {
            $report.Add('')
            $report.Add("#### $($schedule.name)")
            $report.Add('')
            Add-ScheduleDetails $schedule
        }
    }

    if ($schedules.Count -eq 0 -and $runs.Count -eq 0) {
        $report.Add('')
        if ($Name) {
            $report.Add("No schedule named ``$Name`` is configured for this repository.")
        }
        else {
            $report.Add('No Agency schedules are configured for this repository.')
        }
    }

    $report -join [Environment]::NewLine
}
finally {
    try {
        [Console]::OutputEncoding = $originalOutputEncoding
    }
    catch {
        # There is no console to restore.
    }
}
