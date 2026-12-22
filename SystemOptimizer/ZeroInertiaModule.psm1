# Zero Inertia v1.0.0 PowerShell Module
# Provides native terminal automation aligned with Zero Inertia CLI (--version, --help, --list-tweaks, --preview-tweak, --run-tweak, --revert-tweak)

$script:ZeroInertiaProfileActionMap = @{
    Minimal  = @(
        "winutil.consumer-features",
        "winutil.wpbt-disable"
    )
    Balanced = @(
        "winutil.activity-history",
        "winutil.consumer-features",
        "winutil.delivery-optimization",
        "winutil.device-metadata",
        "winutil.pref.disable-bing-search",
        "core.edge-background-killer"
    )
    Standard = @(
        "winutil.activity-history",
        "winutil.consumer-features",
        "winutil.delivery-optimization",
        "winutil.device-metadata",
        "winutil.pref.disable-bing-search",
        "core.edge-background-killer"
    )
    Esports  = @(
        "core.disable-sticky-keys",
        "core.optimize-visual-effects",
        "core.edge-background-killer",
        "core.startup-apps-delay",
        "winutil.pref.disable-mouse-accel",
        "winutil.background-apps-disable"
    )
    Thermal  = @(
        "core.edge-background-killer",
        "core.disable-taskbar-clutter",
        "winutil.background-apps-disable"
    )
    Advanced = @(
        "winutil.activity-history",
        "winutil.consumer-features",
        "winutil.delivery-optimization",
        "winutil.device-metadata",
        "winutil.pref.disable-bing-search",
        "winutil.edge-debloat",
        "winutil.explorer-home-gallery",
        "winutil.background-apps-disable",
        "core.disable-copilot-recall",
        "core.edge-background-killer"
    )
}

function Resolve-ZeroInertiaExecutable {
    $candidates = @(
        (Join-Path $PSScriptRoot "bin\Release\net8.0-windows\win-x64\publish\ZeroInertia.exe"),
        (Join-Path $PSScriptRoot "bin\Release\net8.0-windows\win-x64\ZeroInertia.exe"),
        (Join-Path $PSScriptRoot "bin\Debug\net8.0-windows\win-x64\ZeroInertia.exe"),
        (Join-Path $PSScriptRoot "ZeroInertia.exe")
    )

    foreach ($candidate in $candidates) {
        if (Test-Path $candidate) {
            return $candidate
        }
    }

    throw "ZeroInertia executable not found. Build or publish ZeroInertia first (ZeroInertia.exe)."
}

function ConvertTo-ZeroInertiaArgument {
    param([string]$Value)

    if ($Value -notmatch '[\s"]') { return $Value }
    # Windows argument rules: double backslashes before a quote, then escape the quote.
    return '"' + (($Value -replace '(\\*)"', '$1$1\"') -replace '(\\+)$', '$1$1') + '"'
}

# Runs the CLI, waits for it to finish and returns its exit code and output lines.
function Start-ZeroInertiaCli {
    param(
        [Parameter(Mandatory = $true)]
        [string[]]$Arguments
    )

    $startInfo = New-Object System.Diagnostics.ProcessStartInfo
    $startInfo.FileName = Resolve-ZeroInertiaExecutable
    $startInfo.Arguments = ($Arguments | ForEach-Object { ConvertTo-ZeroInertiaArgument $_ }) -join ' '
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $startInfo.StandardOutputEncoding = [System.Text.Encoding]::UTF8
    $startInfo.StandardErrorEncoding = [System.Text.Encoding]::UTF8

    $process = New-Object System.Diagnostics.Process
    $process.StartInfo = $startInfo
    try {
        try { [void]$process.Start() }
        catch { throw "Could not start '$($startInfo.FileName)': $($_.Exception.Message)" }

        $errorTask = $process.StandardError.ReadToEndAsync()
        $output = $process.StandardOutput.ReadToEnd()
        $process.WaitForExit()
        $lines = @(($output + "`n" + $errorTask.Result) -split "`r?`n" | Where-Object { $_ -ne '' })
        return [pscustomobject]@{ ExitCode = $process.ExitCode; Output = $lines }
    }
    finally {
        $process.Dispose()
    }
}

function Invoke-ZeroInertiaCli {
    param(
        [Parameter(Mandatory = $true)]
        [string[]]$Arguments
    )

    $result = Start-ZeroInertiaCli -Arguments $Arguments
    if ($result.ExitCode -ne 0) {
        throw "ZeroInertia exited with code $($result.ExitCode) for '$($Arguments -join ' ')'. $($result.Output -join ' ')"
    }
    $result.Output
}

# Runs every id even when one fails, and returns one result object per id.
function Invoke-ZeroInertiaActionList {
    param(
        [Parameter(Mandatory = $true)]
        [string[]]$ActionIds,

        [switch]$Preview
    )

    $command = if ($Preview) { '--preview-tweak' } else { '--run-tweak' }
    $counts = @{ Applied = 0; Previewed = 0; Unchanged = 0; Failed = 0 }
    foreach ($actionId in $ActionIds) {
        $result = Start-ZeroInertiaCli -Arguments @($command, $actionId)
        $text = $result.Output -join "`n"
        $status = if ($result.ExitCode -ne 0) { 'Failed' }
            elseif ($Preview) { 'Previewed' }
            elseif ($text -match ': NoChange: ') { 'Unchanged' }
            else { 'Applied' }
        $counts[$status]++
        [pscustomobject]@{ ActionId = $actionId; Status = $status; ExitCode = $result.ExitCode; Message = $text }
    }

    $summary = if ($Preview) { "$($counts.Previewed) previewed, $($counts.Failed) failed. Nothing was changed." }
        else { "$($counts.Applied) applied, $($counts.Unchanged) unchanged, $($counts.Failed) failed." }
    if ($counts.Failed -gt 0) {
        Write-Warning "ZeroInertia: $summary See the Message of each failed result. Applying tweaks needs an Administrator terminal."
    }
    else {
        Write-Host "ZeroInertia: $summary" -ForegroundColor Cyan
    }
}

function Get-ZeroInertiaVersion {
    <#
    .SYNOPSIS
    Prints the installed Zero Inertia product name and version (--version).
    #>
    [CmdletBinding()]
    param()

    Invoke-ZeroInertiaCli -Arguments @("--version")
}

function Get-ZeroInertiaTweaks {
    <#
    .SYNOPSIS
    Lists all recoverable tweaks supported by ZeroInertia CLI.
    #>
    [CmdletBinding()]
    param()

    Invoke-ZeroInertiaCli -Arguments @("--list-tweaks")
}

function Get-ZeroInertiaTweakPreview {
    <#
    .SYNOPSIS
    Previews a recoverable tweak action cleanly without mutating system state.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$ActionId
    )

    Invoke-ZeroInertiaCli -Arguments @("--preview-tweak", $ActionId)
}

function Invoke-ZeroInertiaTweak {
    <#
    .SYNOPSIS
    Applies a single recoverable tweak action via ZeroInertia CLI (--run-tweak).
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$ActionId
    )

    Invoke-ZeroInertiaCli -Arguments @("--run-tweak", $ActionId)
}

function Undo-ZeroInertiaTweak {
    <#
    .SYNOPSIS
    Reverts a previously applied recoverable tweak action via ZeroInertia CLI (--revert-tweak).
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$ActionId
    )

    Invoke-ZeroInertiaCli -Arguments @("--revert-tweak", $ActionId)
}

function Start-ZeroInertiaOptimization {
    <#
    .SYNOPSIS
    Applies (or previews) a curated set of recoverable ZeroInertia tweaks for a named profile.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $false)]
        [ValidateSet("Minimal", "Balanced", "Standard", "Esports", "Thermal", "Advanced")]
        [string]$Profile = "Balanced",

        [Parameter(Mandatory = $false)]
        [switch]$Preview
    )

    $actionIds = $script:ZeroInertiaProfileActionMap[$Profile]
    Write-Host "ZeroInertia: $(if ($Preview) { 'Previewing' } else { 'Applying' }) $Profile profile ($($actionIds.Count) recoverable tweak(s))..." -ForegroundColor Cyan

    Invoke-ZeroInertiaActionList -ActionIds $actionIds -Preview:$Preview
}

function Enable-ZeroInertiaGamingMode {
    <#
    .SYNOPSIS
    Applies (or previews) the recoverable Esports gaming profile via ZeroInertia CLI.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $false)]
        [switch]$Preview
    )

    Start-ZeroInertiaOptimization -Profile "Esports" -Preview:$Preview
}

function Import-ZeroInertiaProfile {
    <#
    .SYNOPSIS
    Applies (or previews) the recoverable tweaks listed in a JSON profile, including profiles exported by the app.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path,

        [Parameter(Mandatory = $false)]
        [switch]$Preview
    )

    if (-not (Test-Path $Path)) {
        throw "Profile file not found at $Path"
    }

    $data = Get-Content -Path $Path -Raw -Encoding UTF8 | ConvertFrom-Json
    # ActionIds covers every tweak the CLI can apply. Files saved by v1.0.0 only have display names, which the CLI accepts too.
    $actionIds = @($data.ActionIds | Where-Object { $_ })
    if ($actionIds.Count -eq 0) {
        $actionIds = @($data.EnabledTweaks | Where-Object { $_ })
    }
    elseif (@($data.EnabledTweaks).Count -gt $actionIds.Count) {
        Write-Warning "ZeroInertia: $(@($data.EnabledTweaks).Count - $actionIds.Count) tweak(s) in this profile can only be applied from the app and are left out."
    }

    if ($actionIds.Count -eq 0) {
        throw "The profile lists no tweaks. It needs an 'ActionIds' or 'EnabledTweaks' array. Run Get-ZeroInertiaTweaks to list supported ids."
    }

    Invoke-ZeroInertiaActionList -ActionIds $actionIds -Preview:$Preview
}

Export-ModuleMember -Function Get-ZeroInertiaVersion, Get-ZeroInertiaTweaks, Get-ZeroInertiaTweakPreview, Invoke-ZeroInertiaTweak, Undo-ZeroInertiaTweak, Start-ZeroInertiaOptimization, Enable-ZeroInertiaGamingMode, Import-ZeroInertiaProfile
