# Read-only evidence collector. This script never invokes the application or changes the registry.
[CmdletBinding()]
param(
    [ValidateSet('Before', 'Applied', 'Restored', 'Interrupted', 'Observation')]
    [string] $Phase = 'Observation',
    [string] $PublishDirectory
)

# Windows PowerShell leaves $PSScriptRoot empty inside param() when a script starts with -File.
if (-not $PublishDirectory) { $PublishDirectory = Join-Path $PSScriptRoot '../SystemOptimizer/bin/Release/net8.0-windows/win-x64/publish' }

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
    throw 'Windows is required; no evidence was collected.'
}

function Read-RegistryTree([Microsoft.Win32.RegistryKey] $Root, [string] $Path) {
    $key = $Root.OpenSubKey($Path, $false)
    if ($null -eq $key) { return [ordered]@{ Path = $Path; Exists = $false } }
    try {
        $values = @(foreach ($name in ($key.GetValueNames() | Sort-Object)) {
            $kind = $key.GetValueKind($name)
            $data = $key.GetValue($name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
            $encoding = 'Json'
            if ($data -is [byte[]]) { $data = [Convert]::ToBase64String($data); $encoding = 'Base64' }
            [ordered]@{ Name = $name; Kind = $kind.ToString(); Encoding = $encoding; Data = $data }
        })
        $children = @(foreach ($child in ($key.GetSubKeyNames() | Sort-Object)) {
            Read-RegistryTree $Root ($Path + '\' + $child)
        })
        return [ordered]@{ Path = $Path; Exists = $true; Values = $values; Children = $children }
    }
    finally { $key.Dispose() }
}

$publishRoot = (Resolve-Path -LiteralPath $PublishDirectory).Path
if (-not (Test-Path -LiteralPath (Join-Path $publishRoot 'ZeroInertia.exe') -PathType Leaf)) {
    throw 'The selected directory does not contain the published ZeroInertia.exe.'
}
$payload = @(Get-ChildItem -LiteralPath $publishRoot -File -Recurse | Sort-Object FullName | ForEach-Object {
    [ordered]@{
        Path = $_.FullName.Substring($publishRoot.Length).TrimStart('\', '/')
        Bytes = $_.Length
        Sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
    }
})
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
try {
    $sid = $identity.User.Value
    $elevated = ([Security.Principal.WindowsPrincipal]::new($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}
finally { $identity.Dispose() }

$clsid = 'Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}'
$root = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::CurrentUser, [Microsoft.Win32.RegistryView]::Registry64)
try {
    $ancestors = @(foreach ($path in @('Software', 'Software\Classes', 'Software\Classes\CLSID')) {
        $key = $root.OpenSubKey($path, $false)
        try { [ordered]@{ Path = $path; Exists = ($null -ne $key) } }
        finally { if ($null -ne $key) { $key.Dispose() } }
    })
    $registry = Read-RegistryTree $root $clsid
}
finally { $root.Dispose() }

$journalFolder = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'ZeroInertia\recovery\operations'
$records = @(foreach ($file in @(Get-ChildItem -LiteralPath $journalFolder -Filter '*.json' -File -ErrorAction SilentlyContinue)) {
    $record = [ordered]@{ Path = $file.FullName; Sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash; Bytes = $file.Length }
    if ($file.Length -gt 1MB) { $record.ReadError = 'Record exceeds the application size limit.'; $record; continue }
    try {
        $saved = (Get-Content -LiteralPath $file.FullName -Raw -Encoding UTF8 | ConvertFrom-Json).Manifest
        if ($saved.ActionId -ne 'shell.classic-context-menu') { continue }
        $record.Stage = $saved.Stage
        $record.OperationId = $saved.OperationId
        $record.IdentityMatches = ($saved.Identity -ceq ($env:COMPUTERNAME + ':' + $sid))
    }
    catch { $record.ReadError = $_.Exception.Message }
    $record
})
$journal = [ordered]@{ Path = $journalFolder; Exists = ($records.Count -gt 0); Records = $records }

[ordered]@{
    SchemaVersion = 1
    CapturedUtc = [DateTimeOffset]::UtcNow.ToString('O')
    Phase = $Phase
    EvidenceClass = 'ReadOnlyObservation'
    GatePassed = $false
    Environment = [ordered]@{
        Machine = $env:COMPUTERNAME; UserSid = $sid; Elevated = $elevated
        OSVersion = [Environment]::OSVersion.Version.ToString()
        Is64BitOS = [Environment]::Is64BitOperatingSystem
        Is64BitProcess = [Environment]::Is64BitProcess
        PowerShell = $PSVersionTable.PSVersion.ToString()
    }
    PublishDirectory = $publishRoot
    Payload = $payload
    Ancestors = $ancestors
    Registry64CurrentUser = $registry
    Journal = $journal
    Limitations = @(
        'Phase is an operator label, not a verified operation outcome.',
        'Collection is not atomic; stop application activity before collecting.',
        'This does not validate journal schema, shell behavior, ACLs, offline operation, or VM isolation.',
        'No application command was executed; a disposable environment must be established separately.'
    )
} | ConvertTo-Json -Depth 64
